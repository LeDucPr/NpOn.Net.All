using System.ServiceModel;
using Controllers.NpOn.SSO.OutputModels;
using Controllers.NpOn.SSO.Requests;
using Microsoft.AspNetCore.Authorization;
using NpOn.Grpc.Contracts;

namespace Controllers.NpOn.SSO.InterfaceGrpcControllers;

[ServiceContract]
public interface IAccountGrpcController
{
    [OperationContract]
    [AllowAnonymous]
    Task<CommonApiResponse<AccountLoginResponseWrapper>> Login(AccountLoginRequest request);
}
