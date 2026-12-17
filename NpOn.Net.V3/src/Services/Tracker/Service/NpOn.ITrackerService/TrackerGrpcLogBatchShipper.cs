using System.Text.Json;
using MicroServices.Tracker.Contract.NpOn.TrackerServiceCommand.Commands;
using MicroServices.Tracker.Definitions.NpOn.TrackerEnum;
using NpOn.Observability.Tracker;

namespace MicroServices.Tracker.Service.NpOn.ITrackerService;

/// <summary>
/// Code-First gRPC adapter implementing <see cref="ITrackerLogBatchShipper"/> over <see cref="ITrackerLogService"/>.
/// Maps <see cref="TrackerTelemetryRecord"/> entries into <see cref="TrackerLogAddCommand"/> with sensitive-key masking.
/// </summary>
public sealed class TrackerGrpcLogBatchShipper(ITrackerLogService trackerLogService) : ITrackerLogBatchShipper
{
    public async Task<bool> ShipBatchAsync(
        IReadOnlyList<TrackerTelemetryRecord> batch,
        CancellationToken cancellationToken = default)
    {
        if (batch is not { Count: > 0 })
            return true;

        cancellationToken.ThrowIfCancellationRequested();

        var commands = new TrackerLogAddCommand[batch.Count];
        for (int i = 0; i < batch.Count; i++)
        {
            commands[i] = ToCommand(batch[i]);
        }

        var response = await trackerLogService.PushLogs(commands).ConfigureAwait(false);
        return response?.Status == true;
    }

    public static TrackerLogAddCommand ToCommand(TrackerTelemetryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var maskedAttributes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (record.Attributes is { Count: > 0 })
        {
            foreach (KeyValuePair<string, string> kvp in record.Attributes)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key))
                    continue;

                maskedAttributes[kvp.Key] = SensitiveDataMasker.IsSensitiveKey(kvp.Key)
                    ? TrackerPipelineConstants.MaskedValue
                    : SensitiveDataMasker.Truncate(kvp.Value, TrackerPipelineConstants.MaxAttributeValueLength);
            }
        }

        ETrackerLogType[] logTypes;
        if (record.TrackerLogTypes is { Length: > 0 })
        {
            logTypes = new ETrackerLogType[record.TrackerLogTypes.Length];
            for (int i = 0; i < record.TrackerLogTypes.Length; i++)
            {
                logTypes[i] = (ETrackerLogType)(byte)record.TrackerLogTypes[i];
            }
        }
        else
        {
            logTypes = [ETrackerLogType.TraceLog];
        }

        Guid? parsedProcessUid = Guid.TryParse(record.ProcessUid, out Guid parsed) && parsed != Guid.Empty
            ? parsed
            : null;

        DateTime eventDateUtc = record.EventDateUnixMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(record.EventDateUnixMs).UtcDateTime
            : DateTime.UtcNow;

        return new TrackerLogAddCommand
        {
            EventDate = eventDateUtc,
            Level = (ETrackerLogLevel)(byte)record.Level,
            Source = SensitiveDataMasker.Truncate(record.Source, TrackerPipelineConstants.MaxAttributeValueLength) ?? string.Empty,
            Message = SensitiveDataMasker.Truncate(record.Message, TrackerPipelineConstants.MaxMessageLength) ?? string.Empty,
            TrackerLogTypes = logTypes,
            Attributes = maskedAttributes,
            TraceId = record.TraceId,
            CorrelationId = record.CorrelationId,
            ServiceName = record.ServiceName,
            ActionName = record.ActionName,
            Category = (ETrackerLogCategory)(int)record.Category,
            SeverityBucket = (ETrackerSeverityBucket)(int)record.SeverityBucket,
            IsSuccess = record.IsSuccess,
            HasWarning = record.HasWarning,
            StatusCode = record.StatusCode,
            DurationMs = record.DurationMs,
            QueryCode = record.QueryCode,
            TelemetryErrorCode = record.ErrorCode,
            ErrorMessage = SensitiveDataMasker.Truncate(record.ErrorMessage, TrackerPipelineConstants.MaxErrorMessageLength),
            InputPayload = SensitiveDataMasker.Truncate(record.InputPayload, TrackerPipelineConstants.MaxInputPayloadLength),
            OutputSummary = SensitiveDataMasker.Truncate(record.OutputSummary, TrackerPipelineConstants.MaxOutputSummaryLength),
            ClientIp = record.ClientIp,
            AccountId = record.AccountId,
            ProcessUId = parsedProcessUid,
            SpanId = record.SpanId,
            ParentSpanId = record.ParentSpanId,
            TargetService = record.TargetService,
            TargetEndpoint = record.TargetEndpoint,
            AttributesJson = maskedAttributes.Count > 0
                ? JsonSerializer.Serialize(maskedAttributes)
                : string.Empty
        };
    }
}

public static class TrackerTelemetryRecordCommandExtensions
{
    public static TrackerLogAddCommand ToCommand(this TrackerTelemetryRecord record) =>
        TrackerGrpcLogBatchShipper.ToCommand(record);
}
