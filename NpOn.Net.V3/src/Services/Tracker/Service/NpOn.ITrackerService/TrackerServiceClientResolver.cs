using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NpOn.Grpc.Interceptors;
using NpOn.Observability.Tracker;

namespace MicroServices.Tracker.Service.NpOn.ITrackerService;

public sealed class TrackerServiceClientResolver : SharedGrpcClientResolver
{
    protected override Func<IServiceCollection, string, Task> RegistrationAction =>
        (services, url) =>
        {
            services.RegisterGrpcClientLoadBalancing<ITrackerLogService>(url);
            services.TryAddTransient<ITrackerLogBatchShipper, TrackerGrpcLogBatchShipper>();
            return Task.CompletedTask;
        };
}
