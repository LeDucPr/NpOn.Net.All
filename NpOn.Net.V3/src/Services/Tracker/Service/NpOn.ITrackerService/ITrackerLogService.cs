using System.ServiceModel;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceCommand.Commands;
using NpOn.Grpc.Contracts;

namespace MicroServices.Tracker.Service.NpOn.ITrackerService;

[ServiceContract]
public interface ITrackerLogService
{
    [OperationContract]
    Task<CommonResponse> PushLogs(TrackerLogAddCommand[]? commands);
}
