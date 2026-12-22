using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga;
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
using Common.Extensions.NpOn.Saga.Runtime;
using NpOn.Data.Postgres;

namespace MicroServices.Account.Service.NpOn.AccountService.Services;

public sealed class AccountInfoService(
    IPostgresFactoryWrapper baseRepository,
    IAccountInfoStorageAdapter accountInfoStorageAdapter,
    ILogger<AccountInfoService> logger,
    ISagaRuntimeAccessor? sagaRuntimeAccessor = null
) : CommonService(logger), IAccountInfoService
{
    [PermissionController(AccountPermissionCodes.AccountInfoReadMany, EPermission.SystemAdministrator, EPermission.Administrator, EPermission.User)]
    [PermissionRequired]
    public async Task<CommonResponse<AccountInfoRModel[]?>> AccountInfoGetByAccountIds(
        AccountInfoGetByAccountIdsQuery query)
    {
        return await CommonProcess<AccountInfoRModel[]?>(async response =>
        {
            string[]? stringAccountIds = query.AccountIds
                ?.Select(x => x.AsDefaultString()).ToArray();
            if (stringAccountIds == null || !stringAccountIds.Any())
            {
                response.SetSuccess();
                return;
            }

            List<AccountInfoRModel>? existedAccountInfos =
                await accountInfoStorageAdapter.AccountInfoActiveGetByAccountIds(stringAccountIds);
            response.Data = existedAccountInfos?.ToArray();
            response.SetSuccess();
        });
    }

    [PermissionController(AccountPermissionCodes.AccountInfoRead, EPermission.SystemAdministrator, EPermission.Administrator, EPermission.User)]
    [PermissionRequired]
    public async Task<CommonResponse<AccountInfoRModel?>> AccountInfoGetByAccountId(
        AccountInfoGetByAccountIdQuery query)
    {
        return await CommonProcess<AccountInfoRModel?>(async response =>
        {
            AccountInfoRModel? accountInfoObj =
                await accountInfoStorageAdapter.AccountInfoActiveGetByAccountId(query.AccountId);
            response.Data = accountInfoObj;
            response.SetSuccess();
        });
    }

    [PermissionController(AccountPermissionCodes.AccountInfoManage, EPermission.SystemAdministrator, EPermission.Administrator, EPermission.User)]
    [PermissionRequired]
    public async Task<CommonResponse> AccountInfoAddOrChange(AccountInfoAddOrChangeCommand command)
    {
        return await CommonProcess(async response =>
        {
            AccountInfoRModel? accountInfoObj =
                await accountInfoStorageAdapter.AccountInfoActiveGetByAccountId(command.AccountId);

            var sagaBuilder = baseRepository
                .WithSaga(command.AccountId, sagaRuntimeAccessor)
                .Add([new AccountInfo(command)]);

            if (accountInfoObj != null)
            {
                var accountInfo = new AccountInfo(accountInfoObj);
                accountInfo.ChangeAccountInfoStatus();
                sagaBuilder.Update([accountInfo]);
            }

            bool hasAddress = command.CountryId != null || command.ProvinceId != null || command.DistrictId != null
                              || command.WardId != null || command.AddressLine != null;
            if (hasAddress)
            {
                string accountId = command.AccountId.AsDefaultString();
                AccountAddressRModel? defaultAddressRModel =
                    (await accountInfoStorageAdapter.AccountAddressesDefaultGetByAccountIds([accountId]))?.FirstOrDefault();
                sagaBuilder.Add([new AccountAddress(command)]);

                if (defaultAddressRModel != null)
                {
                    var accountAddress = new AccountAddress(defaultAddressRModel);
                    accountAddress.ChangeAddressType();
                    sagaBuilder.Update([accountAddress]);
                }
            }

            var sagaCommit = await sagaBuilder.CommitAsync(response, "AccountInfo Add or Change fail");
            if (!sagaCommit.Succeeded)
                return;

            response.SetSuccess();
        });
    }

    [PermissionController(AccountPermissionCodes.AccountAddressManage, EPermission.SystemAdministrator, EPermission.Administrator, EPermission.User)]
    [PermissionRequired]
    public async Task<CommonResponse> AccountAddressesAddOrChange(AccountAddressAddOrChangeCommand[] commands)
    {
        return await CommonProcess(async response =>
        {
            if (commands is not { Length: > 0 })
            {
                response.SetSuccess();
                return;
            }

            var invalidAccounts = commands.GroupBy(c => c.AccountId)
                .Where(g => g.Count(c => c.AddressType == EAddressType.Default) > 1)
                .Select(g => g.Key).ToList();
            if (invalidAccounts.Any())
            {
                response.SetFail($"Accounts have more than one default address: {string.Join(", ", invalidAccounts)}");
                return;
            }

            string[] existedDefaultAddressesIds = commands.Select(x => x.AccountId.AsDefaultString()).ToArray();
            List<AccountAddressRModel>? addressRModels =
                await accountInfoStorageAdapter.AccountAddressesDefaultGetByAccountIds(existedDefaultAddressesIds);

            List<AccountAddress> accountAddressesAdd = commands.Select(c => new AccountAddress(c)).ToList();

            var sagaBuilder = baseRepository
                .WithSaga(commands[0].AccountId, sagaRuntimeAccessor)
                .Add(accountAddressesAdd);

            if (addressRModels is { Count: > 0 })
            {
                List<AccountAddress> accountAddressesChange = [];
                foreach (var addressRModel in addressRModels)
                {
                    var accountAddress = new AccountAddress(addressRModel);
                    accountAddress.ChangeAddressType();
                    accountAddressesChange.Add(accountAddress);
                }

                sagaBuilder.Update(accountAddressesChange);
            }

            var sagaCommit = await sagaBuilder.CommitAsync(response, "AccountAddresses Add or Change fail");
            if (!sagaCommit.Succeeded)
                return;

            response.SetSuccess();
        });
    }
}
