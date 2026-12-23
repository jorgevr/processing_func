using System.Diagnostics.Metrics;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Infrastructure.Telemetry;

/// <summary>
/// Emits processing metrics via System.Diagnostics.Metrics, registered as an OTel instrument
/// in Program.cs. Each counter/histogram is tagged with dataset_id for per-dataset visibility.
/// </summary>
public sealed class ProcessingMetricsEmitter : IProcessingMetricsEmitter, IDisposable
{
    public static readonly string MeterName = "DatasetProcessingFunction";

    private readonly Meter _meter;
    private readonly Counter<long> _recordsProcessed;
    private readonly Counter<long> _validationPassCount;
    private readonly Counter<long> _validationFailCount;
    private readonly Histogram<long> _processingDurationMs;
    private readonly Counter<long> _rowsIn;
    private readonly Counter<long> _rowsOut;
    private readonly Counter<long> _quarantineRowsByReason;
    private readonly Counter<long> _invariantResults;
    private readonly Counter<long> _noOpByCause;
    private readonly Counter<long> _sourceClaimConflicts;

    public ProcessingMetricsEmitter()
    {
        _meter = new Meter(MeterName, "1.0.0");
        _recordsProcessed = _meter.CreateCounter<long>("records_processed", "records",
            "Total records successfully processed to Bronze layer.");
        _validationPassCount = _meter.CreateCounter<long>("validation_pass_count", "records",
            "Total records that passed validation.");
        _validationFailCount = _meter.CreateCounter<long>("validation_fail_count", "records",
            "Total records that failed validation.");
        _processingDurationMs = _meter.CreateHistogram<long>("processing_duration_ms", "ms",
            "End-to-end processing duration per dataset.");
        _rowsIn = _meter.CreateCounter<long>("rows_in", "records", "Source rows read.");
        _rowsOut = _meter.CreateCounter<long>("rows_out", "records",
            "Rows written, tagged destination (silver or quarantine).");
        _quarantineRowsByReason = _meter.CreateCounter<long>("quarantine_rows_by_reason", "records",
            "Rows quarantined, tagged reason.");
        _invariantResults = _meter.CreateCounter<long>("invariant_results", "runs",
            "Runs by reconciliation result; a violation dead-letters and is counted in dead_letters_by_reason.");
        _noOpByCause = _meter.CreateCounter<long>("no_op_by_cause", "messages",
            "Deliveries that ended without work, tagged cause.");
        _sourceClaimConflicts = _meter.CreateCounter<long>("source_claim_conflicts", "messages",
            "Deliveries that met another event's unexpired claim on the source.");
    }

    public void Emit(ProcessingMetrics metrics)
    {
        var tag = new KeyValuePair<string, object?>("dataset_id", metrics.DatasetId);
        _recordsProcessed.Add(metrics.RecordsProcessed, tag);
        _validationPassCount.Add(metrics.ValidationPassCount, tag);
        _validationFailCount.Add(metrics.ValidationFailCount, tag);
        _processingDurationMs.Record(metrics.ProcessingDurationMs, tag);

        _rowsIn.Add(metrics.RowsIn, tag);
        _rowsOut.Add(metrics.RecordsProcessed, tag, new("destination", "silver"));
        var quarantined = metrics.QuarantineByReason ?? new Dictionary<string, int>();
        _rowsOut.Add(quarantined.Values.Sum(), tag, new("destination", "quarantine"));
        foreach (var (reason, count) in quarantined)
            _quarantineRowsByReason.Add(count, tag, new("reason", reason));
        _invariantResults.Add(1, tag, new("result", metrics.InvariantResult));
    }

    public void RecordNoOp(string datasetId, string cause) =>
        _noOpByCause.Add(1, new("dataset_id", datasetId), new("cause", cause));

    public void RecordSourceClaimConflict(string datasetId) =>
        _sourceClaimConflicts.Add(1, new KeyValuePair<string, object?>("dataset_id", datasetId));

    public void Dispose() => _meter.Dispose();
}
