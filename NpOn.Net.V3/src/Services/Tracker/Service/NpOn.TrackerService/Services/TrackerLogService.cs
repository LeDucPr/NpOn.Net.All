using MicroServices.Tracker.Contract.NpOn.TrackerServiceCommand.Commands;
using MicroServices.Tracker.Service.NpOn.ITrackerService;
using NpOn.Grpc.Contracts;
using NpOn.Hosting.AspNetCore.Services;
using NpOn.Security.Jwt.Attributes;

namespace MicroServices.Tracker.Service.NpOn.TrackerService.Services;

public sealed class TrackerLogService(
    ITrackerLogIngestionQueue ingestionQueue,
    ILogger<TrackerLogService> logger
) : CommonService(logger), ITrackerLogService
{
    [InterServiceOnly]
    public async Task<CommonResponse> PushLogs(TrackerLogAddCommand[]? commands)
    {
        return await CommonProcess((response, _) =>
        {
            TrackerLogMetrics.TrackPushLogsRequest(commands?.Length ?? 0);
            if (commands is not { Length: > 0 })
            {
                response.SetSuccess();
                return Task.CompletedTask;
            }

            int enqueuedCount = ingestionQueue.EnqueueBatch(commands);
            response.TotalRow = enqueuedCount;
            response.SetSuccess();
            return Task.CompletedTask;
        }).ConfigureAwait(false);
    }
}
