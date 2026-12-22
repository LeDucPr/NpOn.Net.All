using MicroServices.Account.Contracts.NpOn.AccountServiceCommand.Events;
using ProtoBuf;
using Common.Extensions.NpOn.Messaging;

namespace MicroServices.Account.Contracts.NpOn.AccountServiceCommand;

/// <summary>
/// Abstract base record for AccountService asynchronous broker integration events.
/// </summary>
[ProtoContract]
[ProtoInclude(100, typeof(AccountSaveLoginEvent))]
[ProtoInclude(200, typeof(SessionRevokedEvent))]
[ProtoInclude(300, typeof(AccountDisabledEvent))]
[ProtoInclude(400, typeof(PermissionUpdatedEvent))]
public abstract record BaseAccountCommonEvent : CommonMessageContent
{
    protected BaseAccountCommonEvent()
    {
    }
}
