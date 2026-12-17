using System.ServiceModel;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using NpOn.Grpc.Contracts;

namespace MicroServices.Account.Service.NpOn.IAccountService;

[ServiceContract]
public interface IAccountGroupService
{
    [OperationContract]
    Task<CommonResponse> GroupAddOrChange(AccountGroupAddOrChangeCommand command);

    [OperationContract]
    Task<CommonResponse> GroupCopy(AccountGroupCopyCommand command);

    [OperationContract]
    Task<CommonResponse> Search(AccountGroupSearchQuery query);

    [OperationContract]
    Task<CommonResponse> GroupOrMemberDelete(AccountGroupDeleteCommand command);
}
