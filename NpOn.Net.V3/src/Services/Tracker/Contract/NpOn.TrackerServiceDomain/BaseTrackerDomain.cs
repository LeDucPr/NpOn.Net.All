using Common.Extensions.NpOn.CommonBaseDomain;

namespace MicroServices.Tracker.Contract.NpOn.TrackerServiceDomain;

public abstract record BaseTrackerDomain : BaseDomain
{
    protected BaseTrackerDomain()
    {
    }

    #region Field Config

    public override Dictionary<string, string>? FieldMap { get; set; }

    protected override void FieldMapper()
    {
        FieldMap ??= [];
    }

    #endregion Field Config
}
