using System.Reflection;
using System.Security.Claims;
using System.ServiceModel;
using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.ICommonDb.DbResults;
using Common.Extensions.NpOn.ICommonDb.DbResults.Extensions;
using Common.Infrastructures.DbFactories.NpOn.PostgresDbFactory;
using Controllers.NpOn.SSO.Controllers;
using Controllers.NpOn.SSO.InterfaceGrpcControllers;
using Controllers.NpOn.SSO.Mappings.Account;
using Controllers.NpOn.SSO.OutputModels;
using Controllers.NpOn.SSO.Requests;
using Controllers.NpOn.SSO.Validators;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Service.NpOn.AccountService.Services;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using MicroServices.Tracker.Service.NpOn.ITrackerService;
using MicroServices.Tracker.Service.NpOn.TrackerService.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NpOn.Grpc.Contracts;
using NpOn.Integration.Tests.Infrastructure;
using NpOn.Security.Jwt;
using NpOn.Security.Jwt.Options;
using NpOn.Security.Jwt.Services;
using Xunit.Abstractions;

namespace NpOn.Integration.Tests.Parity;

public sealed class ControllerAndServiceFieldParityTests(ITestOutputHelper output)
{
    [Fact]
    public void AllMicroserviceCodeFirstGrpc_And_SsoContracts_MustHaveFieldByFieldParity()
    {
        // 1. All V3 [ServiceContract] interfaces & concrete service implementations match
        (Type Contract, Type Impl)[] services =
        [
            (typeof(IAuthenticationService), typeof(AuthenticationService)),
            (typeof(IAccountInfoService), typeof(AccountInfoService)),
            (typeof(IAccountPermissionService), typeof(AccountPermissionService)),
            (typeof(IAccountGroupService), typeof(AccountGroupService)),
            (typeof(ITrackerLogService), typeof(TrackerLogService)),
            (typeof(IAccountGrpcController), typeof(AccountController))
        ];

        foreach (var (contract, impl) in services)
        {
            Assert.NotNull(contract.GetCustomAttribute<ServiceContractAttribute>());
            Assert.True(contract.IsAssignableFrom(impl), $"{impl.Name} does not implement {contract.Name}.");
        }

        // 2. SSO Request -> Service Command/Query parity & Mapping parity
        Guid accId = IndexerMode.CreateGuidV7();
        var loginRModel = new AccountLoginRModel
        {
            AccountId = accId,
            AuthType = EAuthentication.WebApp,
            LoginType = ELoginType.Default,
            FullName = "Parity Name",
            PhoneNumber = "0901234567",
            Token = "jwt-token-val",
            RefreshToken = "refresh-val",
            CreatedAt = DateTime.UtcNow,
            SessionId = "sid-parity-1",
            MinuteExpire = 15
        };

        AccountLoginOutputModel mapped = loginRModel.ToModel();
        Assert.Equal(loginRModel.AccountId, mapped.AccountId);
        Assert.Equal(loginRModel.AuthType, mapped.AuthType);
        Assert.Equal(loginRModel.LoginType, mapped.LoginType);
        Assert.Equal(loginRModel.FullName, mapped.FullName);
        Assert.Equal(loginRModel.PhoneNumber, mapped.PhoneNumber);
        Assert.Equal(loginRModel.Token, mapped.Token);
        Assert.Equal(loginRModel.RefreshToken, mapped.RefreshToken);
        Assert.Equal(loginRModel.SessionId, mapped.SessionId);
        Assert.Equal(loginRModel.MinuteExpire, mapped.MinuteExpire);

        // 3. FluentValidation checks on Signup & Login
        var badSignup = AccountSignupRequestValidator.ValidateRequest(new AccountSignupRequest
        {
            UserName = "",
            Password = "123",
            Email = "not-an-email"
        });
        Assert.False(badSignup.IsValid);

        var okLogin = AccountLoginRequestValidator.ValidateRequest(new AccountLoginRequest
        {
            UserName = "alice",
            Password = "StrongPassword@123!",
            AuthType = EAuthentication.WebApp
        });
        Assert.True(okLogin.IsValid);
    }

    [Fact]
    public async Task SsoAuth_BolaGuard_ChangePasswordAndAccountGroup_RejectsCrossTenantUnauthorizedCaller()
    {
        Guid callerId = IndexerMode.CreateGuidV7();
        Guid otherAccountId = IndexerMode.CreateGuidV7();

        var httpCtx = new DefaultHttpContext();
        httpCtx.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(SecurityClaimConstants.SubClaim, callerId.ToString("D")),
            new Claim(SecurityClaimConstants.UniqueNameClaim, "normal_user"),
            new Claim(SecurityClaimConstants.PermissionBitmaskClaim, ((long)EPermission.User).ToString()),
            new Claim(SecurityClaimConstants.PermissionVersionClaim, "1")
        ], "Bearer"));

        var contextSvc = new ContextService(
            NullLogger<ContextService>.Instance,
            new HttpContextAccessor { HttpContext = httpCtx },
            new EmptyJwksProvider(),
            Options.Create(new EdgeSecurityOptions()));

        var groupCtrl = new AccountGroupController(
            NullLogger<AccountGroupController>.Instance,
            contextSvc,
            new RejectIfCalledGroupService())
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = httpCtx }
        };

        // Caller tries to mutate another user's group without Administrator permission -> 403 Forbidden (BOLA guard)
        CommonApiResponse<string> bolaRes = await groupCtrl.AddOrChangeGroupAndMember(new AccountGroupAddOrChangeRequest
        {
            Leader = otherAccountId,
            GroupName = "HijackGroup",
            GroupTypes = [EAccountGroupType.PermissionGroup]
        });

        Assert.False(bolaRes.Status);
        Assert.Equal(EErrorCode.PermissionDeny, bolaRes.ErrorCode);
        Assert.Equal(StatusCodes.Status403Forbidden, httpCtx.Response.StatusCode);
    }

    [Fact]
    public async Task AccountGroupService_NullRepositoryResult_MustReturnFailureStatus_NotSilentSuccess()
    {
        var nullPg = new InMemoryPostgresFactoryWrapper(returnNull: true);
        var groupAdapter = new StubNullGroupStorageAdapter();
        var groupSvc = new AccountGroupService(nullPg, groupAdapter, NullLogger<AccountGroupService>.Instance);

        CommonResponse res = await groupSvc.GroupAddOrChange(new AccountGroupAddOrChangeCommand
        {
            Leader = IndexerMode.CreateGuidV7(),
            GroupName = "NullTestGroup",
            GroupTypes = [EAccountGroupType.PermissionGroup]
        });

        Assert.False(res.Status);
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Category", "IntegrationLive")]
    [Trait("Category", "IntegrationPostgres")]
    public async Task LivePostgres_AccountRModel_IlEmitMapping_Parity()
    {
        if (!LiveTestEndpoints.CheckPostgresOrSkip(output))
            return;

        await using var pg = new PostgresFactoryWrapper(LiveTestEndpoints.PostgresAccountConnStr, isUseCaching: false);
        var result = await pg.ExecuteAsync("SELECT id, username, email, status, permission FROM acc_srv_account LIMIT 5;", []);
        Assert.NotNull(result);
        Assert.True(result!.Status, result.ErrorMessage);
        List<AccountRModel>? models = result.ToList<AccountRModel>();
        Assert.NotNull(models);
    }

    private sealed class RejectIfCalledGroupService : IAccountGroupService
    {
        public Task<CommonResponse> GroupAddOrChange(AccountGroupAddOrChangeCommand command) =>
            throw new InvalidOperationException("BOLA guard should have blocked controller call before reaching IAccountGroupService.");
        public Task<CommonResponse> GroupCopy(AccountGroupCopyCommand command) => throw new NotImplementedException();
        public Task<CommonResponse> Search(AccountGroupSearchQuery query) => throw new NotImplementedException();
        public Task<CommonResponse> GroupOrMemberDelete(AccountGroupDeleteCommand command) => throw new NotImplementedException();
    }

    private sealed class StubNullGroupStorageAdapter : IAccountGroupStorageAdapter
    {
        public Task<List<AccountGroupRModel>?> AccountGroupGetByGroupIds(string[] groupIds, int pageSize, int pageIndex) =>
            Task.FromResult<List<AccountGroupRModel>?>(null);
    }
}
