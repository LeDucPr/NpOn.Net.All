using Common.Extensions.NpOn.CommonMode;
using Controllers.NpOn.SSO.Mappings.Account;
using Controllers.NpOn.SSO.Requests;
using Controllers.NpOn.SSO.Validators;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.IAccountService;
using Microsoft.AspNetCore.Mvc;
using NpOn.Grpc.Contracts;
using NpOn.Security.Jwt.Attributes;
using NpOn.Security.Jwt.Services;

namespace Controllers.NpOn.SSO.Controllers;

public sealed class AccountInfoController(
    ContextService contextService,
    IAccountInfoService accountInfoService,
    ILogger<AccountInfoController> logger
) : BaseSsoController(logger, contextService)
{
    private readonly ContextService _contextService = contextService;

    [PermissionController(AccountPermissionCodes.AccountInfoRead, EPermission.SystemAdministrator, EPermission.Administrator, EPermission.User)]
    [PermissionRequired]
    [HttpPost]
    public async Task<CommonApiResponse<object>> GetAccountInfo()
    {
        return await ProcessRequest<object>(async response =>
        {
            string accountId = _contextService.GetAccountIdAsString() ?? string.Empty;
            if (string.IsNullOrEmpty(accountId))
            {
                response.SetFail("AccountId not null");
                return;
            }

            var accountInfoResponse = await accountInfoService.AccountInfoGetByAccountId(
                new AccountInfoGetByAccountIdQuery
                {
                    AccountId = accountId
                }).ConfigureAwait(false);

            if (!accountInfoResponse.Status)
            {
                response.SetFail("AccountInfo not found");
                return;
            }

            response.Data = new
            {
                Model = accountInfoResponse.Data?.ToModel()
            };
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    [PermissionController(AccountPermissionCodes.AccountInfoManage, EPermission.SystemAdministrator, EPermission.Administrator, EPermission.User)]
    [PermissionRequired]
    [HttpPost]
    public async Task<CommonApiResponse<string>> AddOrChangeAccountInfo([FromBody] AccountInfoAddOrChangeRequest request)
    {
        return await ProcessRequest<string>(async response =>
        {
            var validator = AccountInfoAddOrChangeRequestValidator.ValidateRequest(request);
            if (!validator.IsValid)
            {
                response.SetFail(validator.Errors.Select(p => p.ToString()));
                return;
            }

            string accountId = _contextService.GetAccountIdAsString() ?? string.Empty;
            if (string.IsNullOrEmpty(accountId))
            {
                response.SetFail("AccountId not null");
                return;
            }

            var accountInfoResponse = await accountInfoService
                .AccountInfoAddOrChange(request.ToCommand(accountId))
                .ConfigureAwait(false);
            if (!accountInfoResponse.Status)
            {
                response.SetFail(request.Id == null || request.Id == Guid.Empty ? "add fail" : "update fail");
                return;
            }

            response.Data = request.Id == null || request.Id == Guid.Empty ? "add success" : "update success";
            response.SetSuccess();
        }).ConfigureAwait(false);
    }

    [PermissionController(AccountPermissionCodes.AccountAddressManage, EPermission.SystemAdministrator, EPermission.Administrator, EPermission.User)]
    [PermissionRequired]
    [HttpPost]
    public async Task<CommonApiResponse<string>> AddOrChangeAccountAddress(
        [FromBody] AccountAddressesAddOrChangeRequest request)
    {
        return await ProcessRequest<string>(async response =>
        {
            var validator = AccountAddressesAddOrChangeRequestValidator.ValidateRequest(request);
            if (!validator.IsValid)
            {
                response.SetFail(validator.Errors.Select(p => p.ToString()));
                return;
            }

            Guid accountId = _contextService.GetAccountIdAsString().AsDefaultGuid();
            if (accountId == Guid.Empty)
            {
                response.SetFail("AccountId not null");
                return;
            }

            var accountInfoResponse = await accountInfoService
                .AccountAddressesAddOrChange([request.ToCommand(accountId)])
                .ConfigureAwait(false);
            if (!accountInfoResponse.Status)
            {
                response.SetFail("Address Add/Change fail");
                return;
            }

            response.Data = "Address Add/Change success";
            response.SetSuccess();
        }).ConfigureAwait(false);
    }
}
