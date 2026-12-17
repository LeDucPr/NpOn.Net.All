using Common.Extensions.NpOn.CommonEnums;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceCommand.Commands;
using NpOn.Grpc.Contracts;
using ProtoBuf;

namespace MicroServices.Tracker.Contract.NpOn.TrackerServiceCommand;

/// <summary>
/// Abstract base record for all TrackerService gRPC commands and queries.
/// </summary>
[ProtoContract]
[ProtoInclude(100, typeof(TrackerLogAddCommand))]
public abstract record BaseTrackerCommand : CommonAbsQuery
{
    protected BaseTrackerCommand()
    {
    }

    [ProtoMember(1)] public override bool Status { get; set; }
    [ProtoMember(2)] public override EErrorCode? ErrorCode { get; set; }
    [ProtoMember(3)] public override string? Object { get; set; }
    [ProtoMember(4)] public override DateTime QueryUtcTime { get; set; } = DateTime.UtcNow;
    [ProtoMember(5)] public virtual Guid? ProcessUId { get; set; }
}
