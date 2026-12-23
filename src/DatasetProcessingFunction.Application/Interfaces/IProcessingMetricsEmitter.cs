using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Application.Interfaces;

/// <summary>Emits processing metrics as OpenTelemetry instruments (FR-021, R3.8).</summary>
public interface IProcessingMetricsEmitter
{
    /// <summary>Per-run counts: rows in, rows out by destination, quarantine by reason, invariant result, duration.</summary>
    void Emit(ProcessingMetrics metrics);

    /// <summary>A delivery that ended without work; <paramref name="cause"/> is the no-op outcome name.</summary>
    void RecordNoOp(string datasetId, string cause);

    /// <summary>A delivery that met another event's unexpired claim on the same source (R3.10).</summary>
    void RecordSourceClaimConflict(string datasetId);
}
