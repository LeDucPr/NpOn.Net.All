using System.Runtime.CompilerServices;
using Common.Extensions.NpOn.Saga;

// Preserve 3.0.x binary compatibility for consumers compiled against NpOn.Saga
// after moving the pure-CLR telemetry port into NpOn.Core so NpOn.Platform
// does not transitively pull NpOn.Data via NpOn.Saga.
[assembly: TypeForwardedTo(typeof(ESagaTelemetryStage))]
[assembly: TypeForwardedTo(typeof(SagaTelemetryEvent))]
[assembly: TypeForwardedTo(typeof(ISagaTelemetryObserver))]
