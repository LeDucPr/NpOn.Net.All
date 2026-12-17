namespace MicroServices.Tracker.Definitions.NpOn.TrackerConstant;

/// <summary>
/// Messaging and channel constants shared by <c>NpOn.TrackerService</c> components.
/// </summary>
public static class TrackerConstants
{
    public const string DefaultNormalKafkaTopic = "npon.logs.normal";
    public const string DefaultWarningKafkaTopic = "npon.logs.warning";
    public const string DefaultErrorKafkaTopic = "npon.logs.error";
    public const string WarningBroadcastChannel = "npon.tracker.warning.broadcast";
}
