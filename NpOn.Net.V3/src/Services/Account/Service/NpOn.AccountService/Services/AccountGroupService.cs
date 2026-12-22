using Common.Extensions.NpOn.CommonEnums;
using Common.Extensions.NpOn.CommonMode;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Commands;
using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Queries;
using MicroServices.Account.Contracts.NpOn.AccountServiceDomain.Domains;
using MicroServices.Account.Contracts.NpOn.AccountServiceReadModel.ReadModels;
using MicroServices.Account.Definitions.NpOn.AccountEnum;
using MicroServices.Account.Definitions.NpOn.ShareAccountConstant;
using MicroServices.Account.Service.NpOn.IAccountService;
using MicroServices.Account.StorageAdapter.NpOn.AccountStorageAdapter;
using Microsoft.Extensions.Logging;
using NpOn.Grpc.Contracts;
using NpOn.Hosting.AspNetCore.Services;
using NpOn.Security.Jwt.Attributes;
using NpOn.Data.Postgres;

namespace MicroServices.Account.Service.NpOn.AccountService.Services;

public sealed class AccountGroupService(
    IPostgresFactoryWrapper baseRepository,
    IAccountGroupStorageAdapter accountGroupStorageAdapter,
    ILogger<AccountGroupService> logger
) : CommonService(logger), IAccountGroupService
{
    private const int GroupCopyBatchSize = 300;
    private const int FirstPageIndex = 0;

    [PermissionController(AccountPermissionCodes.AccountGroupManage, EPermission.SystemAdministrator, EPermission.Administrator, EPermission.User)]
    [PermissionRequired]
    public async Task<CommonResponse> GroupAddOrChange(AccountGroupAddOrChangeCommand command)
    {
        return await CommonProcess(async response =>
        {
            if (command.GroupId == null || command.GroupId == Guid.Empty)
            {
                command.GroupId = IndexerMode.CreateGuidV7();
            }
            else
            {
                AccountGroupRModel? existedGroup =
                    (await accountGroupStorageAdapter.AccountGroupGetByGroupIds(
                        [command.GroupId.AsDefaultString()], 1, 0))?.FirstOrDefault();
                if (existedGroup == null)
                {
                    response.SetFail("AccountGroup Invalid");
                    return;
                }

                if (existedGroup.Leader != command.Leader)
                {
                    response.SetFail("Cannot Change Leader/Director");
                    return;
                }

                if (command.GroupTypes.CombineFlags() != existedGroup.GroupType)
                {
                    response.SetFail("Cannot Change GroupType");
                    return;
                }
            }

            List<AccountGroup> accountGroups = command.FromCommand();
            if (!((await baseRepository.Merge(accountGroups, true))?.Status ?? false))
            {
                string err = command.GroupId != null ? "AccountGroup Change fail" : "AccountGroup Add fail";
                response.SetFail(err);
                return;
            }

            response.SetSuccess();
        });
    }

    [PermissionController(AccountPermissionCodes.AccountGroupCopy, EPermission.SystemAdministrator, EPermission.Administrator, EPermission.User)]
    [PermissionRequired]
    public async Task<CommonResponse> GroupCopy(AccountGroupCopyCommand command)
    {
        return await CommonProcess(async response =>
        {
            List<AccountGroupRModel> allExistedAccountGroups = [];
            for (int pageIndex = FirstPageIndex; ; pageIndex++)
            {
                List<AccountGroupRModel>? existedAccountGroups =
                    await accountGroupStorageAdapter.AccountGroupGetByGroupIds(
                        [command.GroupIdNeedCopy.AsDefaultString()], GroupCopyBatchSize, pageIndex);
                if (pageIndex == FirstPageIndex && existedAccountGroups is not { Count: > 0 })
                {
                    response.SetFail("AccountGroup Invalid");
                    return;
                }

                if (existedAccountGroups is not { Count: > 0 })
                    break;

                allExistedAccountGroups.AddRange(existedAccountGroups);

                if (existedAccountGroups.Count < GroupCopyBatchSize)
                    break;
            }

            if (command.RequesterLeader.HasValue && !command.IsAdmin)
            {
                if (command.RequesterLeader.Value == Guid.Empty ||
                    !allExistedAccountGroups.All(g => g.Leader == command.RequesterLeader.Value))
                {
                    response.SetFail(EErrorCode.PermissionDeny);
                    return;
                }
            }

            List<AccountGroup>? accountGroups = command.FromCommand(
                allExistedAccountGroups.Select(x => x.Member.AsDefaultGuid()).ToArray());

            if (accountGroups is not { Count: > 0 })
            {
                response.SetFail("AccountGroup Copy Invalid");
                return;
            }

            if (!((await baseRepository.Merge(accountGroups, true))?.Status ?? false))
            {
                response.SetFail("AccountGroup Copy fail");
                return;
            }

            response.SetSuccess();
        });
    }

    [PermissionController(AccountPermissionCodes.AccountGroupSearch, EPermission.SystemAdministrator, EPermission.Administrator, EPermission.User)]
    [PermissionRequired]
    public async Task<CommonResponse> Search(AccountGroupSearchQuery query)
    {
        return await CommonProcess(async response =>
        {
            if (query.PageSize <= 0)
            {
                response.SetFail("PageSize must be greater than zero");
                return;
            }

            if (query.PageIndex < 0)
            {
                response.SetFail("PageIndex must be non-negative");
                return;
            }

            var groupIds = new List<string>();
            if (!string.IsNullOrWhiteSpace(query.Keyword) && Guid.TryParse(query.Keyword.Trim(), out Guid keywordGuid))
                groupIds.Add(keywordGuid.ToString("D"));
            if (!string.IsNullOrWhiteSpace(query.Leader) && Guid.TryParse(query.Leader.Trim(), out Guid leaderGuid))
                groupIds.Add(leaderGuid.ToString("D"));

            if (groupIds.Count > 0)
            {
                _ = await accountGroupStorageAdapter.AccountGroupGetByGroupIds(
                    groupIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    query.PageSize,
                    query.PageIndex);
            }

            response.SetSuccess();
        });
    }

    [PermissionController(AccountPermissionCodes.AccountGroupDelete, EPermission.SystemAdministrator, EPermission.Administrator, EPermission.User)]
    [PermissionRequired]
    public async Task<CommonResponse> GroupOrMemberDelete(AccountGroupDeleteCommand command)
    {
        return await CommonProcess(async response =>
        {
            List<AccountGroup> accountGroups = command.FromCommand();
            if (!((await baseRepository.Delete(accountGroups))?.Status ?? false))
            {
                string err = command.Members is { Length: > 0 }
                    ? $"AccountGroup Delete {command.Members.Length} Member fail"
                    : "AccountGroup Delete fail";
                response.SetFail(err);
                return;
            }

            response.SetSuccess();
        });
    }
}
