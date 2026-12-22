using Common.Extensions.NpOn.CommonMode;
using Common.Extensions.NpOn.Saga.Ports;

namespace Common.Extensions.NpOn.Saga;

/// <summary>
/// Contiguous batch of audit records for bulk binary ingestion.
/// </summary>
public sealed record SagaAuditBatch
{
    public Guid BatchId { get; set; } = IndexerMode.CreateAuditId();
    public List<SagaEntityAudit> Audits { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public SagaAuditBatch()
    {
    }

    public SagaAuditBatch(List<SagaEntityAudit> audits)
    {
        Audits = audits;
    }

    public SagaAuditBatch(IEnumerable<SagaEntityAudit> audits)
    {
        Audits = new List<SagaEntityAudit>(audits);
    }
}
