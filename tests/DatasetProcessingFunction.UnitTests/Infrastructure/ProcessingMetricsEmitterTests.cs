using System.Diagnostics.Metrics;
using DatasetProcessingFunction.Domain.ValueObjects;
using DatasetProcessingFunction.Infrastructure.Telemetry;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Infrastructure;

public sealed class ProcessingMetricsEmitterTests : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly Dictionary<string, long> _counters = new();
    private readonly Dictionary<string, long> _histograms = new();
    private readonly List<(string Name, long Value, Dictionary<string, object?> Tags)> _measurements = [];

    public ProcessingMetricsEmitterTests()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == ProcessingMetricsEmitter.MeterName)
                listener.EnableMeasurementEvents(instrument);
        };

        _listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            lock (_measurements)
                _measurements.Add((instrument.Name, measurement,
                    tags.ToArray().ToDictionary(t => t.Key, t => t.Value)));
            if (instrument is Counter<long>)
                _counters[instrument.Name] = _counters.GetValueOrDefault(instrument.Name) + measurement;
            else if (instrument is Histogram<long>)
                _histograms[instrument.Name] = measurement;
        });

        _listener.Start();
    }

    [Fact]
    public void Emit_ValidMetrics_RecordsAllCounters()
    {
        using var emitter = new ProcessingMetricsEmitter();

        emitter.Emit(new ProcessingMetrics(
            DatasetId: "vendor-abc-20260315-001",
            RecordsProcessed: 10,
            ValidationPassCount: 9,
            ValidationFailCount: 1,
            ProcessingDurationMs: 500,
            SilverPath: new Uri("https://store.blob.core.windows.net/silver/ds/")));

        _listener.RecordObservableInstruments();

        _counters["records_processed"].Should().Be(10);
        _counters["validation_pass_count"].Should().Be(9);
        _counters["validation_fail_count"].Should().Be(1);
        _histograms["processing_duration_ms"].Should().Be(500);
    }

    [Fact]
    public void Emit_CalledTwice_AccumulatesCounters()
    {
        using var emitter = new ProcessingMetricsEmitter();

        emitter.Emit(new ProcessingMetrics("ds-001", 5, 5, 0, 100, null));
        emitter.Emit(new ProcessingMetrics("ds-002", 3, 2, 1, 200, null));

        _listener.RecordObservableInstruments();

        _counters["records_processed"].Should().Be(8);
        _counters["validation_pass_count"].Should().Be(7);
        _counters["validation_fail_count"].Should().Be(1);
    }

    private long Sum(string name, string tag, string value) =>
        _measurements.Where(m => m.Name == name && Equals(m.Tags.GetValueOrDefault(tag), value)).Sum(m => m.Value);

    [Fact]
    public void Emit_RowsInAndOut_AreCountedPerDestination()
    {
        using var emitter = new ProcessingMetricsEmitter();

        emitter.Emit(new ProcessingMetrics("ds-1", 7, 7, 3, 10, null, RowsIn: 10,
            QuarantineByReason: new Dictionary<string, int> { ["MISSING_REQUIRED"] = 2, ["DUPLICATE_CONFLICT"] = 1 }));

        _counters["rows_in"].Should().Be(10);
        Sum("rows_out", "destination", "silver").Should().Be(7);
        Sum("rows_out", "destination", "quarantine").Should().Be(3);
        Sum("quarantine_rows_by_reason", "reason", "MISSING_REQUIRED").Should().Be(2);
        Sum("quarantine_rows_by_reason", "reason", "DUPLICATE_CONFLICT").Should().Be(1);
    }

    [Fact]
    public void Emit_RecordsTheInvariantResultPerRun()
    {
        using var emitter = new ProcessingMetricsEmitter();

        emitter.Emit(new ProcessingMetrics("ds-1", 1, 1, 0, 10, null, RowsIn: 1));

        Sum("invariant_results", "result", "reconciled").Should().Be(1);
    }

    [Fact]
    public void RecordNoOp_CountsByCause()
    {
        using var emitter = new ProcessingMetricsEmitter();

        emitter.RecordNoOp("ds-1", "unchanged_content");
        emitter.RecordNoOp("ds-1", "unchanged_content");
        emitter.RecordNoOp("ds-1", "duplicate_event");

        Sum("no_op_by_cause", "cause", "unchanged_content").Should().Be(2);
        Sum("no_op_by_cause", "cause", "duplicate_event").Should().Be(1);
    }

    [Fact]
    public void RecordSourceClaimConflict_IsCounted()
    {
        using var emitter = new ProcessingMetricsEmitter();

        emitter.RecordSourceClaimConflict("ds-1");

        _counters["source_claim_conflicts"].Should().Be(1);
    }

    public void Dispose() => _listener.Dispose();
}
