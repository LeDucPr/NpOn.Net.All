using System.ServiceModel;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using NpOn.Grpc.Contracts;

namespace MicroServices.Account.Service.NpOn.IAccountService;

[ServiceContract]
public interface IAuthenticationService
{
    [OperationContract]
    Task<CommonResponse<AccountLoginRModel>> Signup(AccountSignupCommand command);

    [OperationContract]
    Task<CommonResponse<bool>> ChangeAccountStatus(AccountSetStatusCommand command);

    [OperationContract]
    Task<CommonResponse<bool>> ChangeAccountPassword(AccountChangePasswordCommand command);

    [OperationContract]
    Task<CommonResponse<AccountLoginRModel>> Login(AccountLoginQuery query);

    [OperationContract]
    Task<CommonResponse<AccountLoginRModel>> RefreshToken(AccountRefreshTokenQuery query);

    [Obsolete("Deprecated in V3; use Stateless Edge Auth (JWKS + EdgeAuthSnapshot).")]
    [OperationContract]
    Task<CommonResponse<AccountLoginRModel>> GetLogonTokenBySessionId(AccountGetLogonInfoBySessionIdQuery query);

    [Obsolete("Deprecated in V3; use Stateless Edge Auth (JWKS + EdgeAuthSnapshot).")]
    [OperationContract]
    Task<CommonResponse<bool>> IsValidLogonPermissionExceptionControllers(
        AccountPermissionExceptionCachingCheckValidQuery query);

    [OperationContract]
    Task<CommonResponse<string>> LogOut(AccountLogoutQuery query);

    [OperationContract]
    Task<CommonResponse<EdgeAuthSnapshotRModel>> GetEdgeAuthSnapshotAsync(EdgeAuthSnapshotRequest request);
}
