namespace DatasetProcessingFunction.Domain.ValueObjects;

/// <summary>
/// What one run did, for the metrics emitter. <see cref="RecordsProcessed"/> is the rows written to silver;
/// <see cref="QuarantineByReason"/> the rows sent to quarantine, by reason code (R3.4, R3.8).
/// </summary>
public sealed record ProcessingMetrics(
    string DatasetId,
    int RecordsProcessed,
    int ValidationPassCount,
    int ValidationFailCount,
    long ProcessingDurationMs,
    Uri? SilverPath,
    int RowsIn = 0,
    IReadOnlyDictionary<string, int>? QuarantineByReason = null,
    string InvariantResult = "reconciled");
