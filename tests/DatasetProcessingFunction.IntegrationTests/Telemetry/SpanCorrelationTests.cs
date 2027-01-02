using System.Diagnostics;
using DatasetProcessingFunction.Domain.Telemetry;
using FluentAssertions;

namespace DatasetProcessingFunction.IntegrationTests.Telemetry;

/// <summary>Spec 004 US3 (FR-010): the request span and every child span carry the message's correlation id.</summary>
[Collection("Telemetry")]
public sealed class SpanCorrelationTests
{
    private const string CorrelationId = "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99";

    private static readonly string[] ChildSpanNames =
    [
        "dataset.adls.read",
        "dataset.csv.parse",
        "dataset.validation.run",
        "dataset.transform",
        "dataset.silver.write",
        "dataset.quarantine.write",
        "dataset.quality.write",
        "dataset.state.write",
        "dataset.validated.publish",
    ];

    private static string? Tag(Activity a) => a.GetTagItem("correlation_id") as string;

    // ActivitySource is process-global: spans from tests running in other classes also reach this host's exporter.
    private static List<Activity> SpansOf(TelemetryTestHost host, ActivityTraceId traceId) =>
        host.Spans.Where(s => s.TraceId == traceId).ToList();

    [Fact]
    public async Task EveryChildSpan_CarriesTheRequestSpansCorrelationId()
    {
        await using var host = await TelemetryTestHost.StartAsync();

        ActivityTraceId traceId;
        using (var root = DatasetActivitySource.Source.StartActivity("dataset.process", ActivityKind.Consumer))
        {
            root.Should().NotBeNull();
            traceId = root!.TraceId;
            root.SetTag("correlation_id", CorrelationId);
            foreach (var name in ChildSpanNames)
            {
                using var child = DatasetActivitySource.Source.StartActivity(name);
                child.Should().NotBeNull(name);
            }
        }

        var spans = SpansOf(host, traceId);
        spans.Should().HaveCount(1 + ChildSpanNames.Length);
        foreach (var span in spans)
            Tag(span).Should().Be(CorrelationId, $"span '{span.OperationName}' must carry the correlation id");
    }

    [Fact]
    public async Task AGrandchildSpan_CarriesTheCorrelationIdToo()
    {
        await using var host = await TelemetryTestHost.StartAsync();

        ActivityTraceId traceId;
        using (var root = DatasetActivitySource.Source.StartActivity("dataset.process"))
        {
            traceId = root!.TraceId;
            root.SetTag("correlation_id", CorrelationId);
            using var child = DatasetActivitySource.Source.StartActivity("dataset.silver.write");
            using var grandchild = DatasetActivitySource.Source.StartActivity("dataset.silver.write.partition");
        }

        var spans = SpansOf(host, traceId);
        spans.Should().HaveCount(3).And.OnlyContain(s => Tag(s) == CorrelationId);
    }

    [Fact]
    public async Task ASpanWithoutARequestAncestor_GetsNoCorrelationId()
    {
        await using var host = await TelemetryTestHost.StartAsync();

        ActivityTraceId traceId;
        using (var span = DatasetActivitySource.Source.StartActivity("dataset.warmup"))
            traceId = span!.TraceId;

        SpansOf(host, traceId).Should().ContainSingle().Which.GetTagItem("correlation_id").Should().BeNull();
    }

    [Fact]
    public async Task AChildThatSetsItsOwnCorrelationId_KeepsIt()
    {
        await using var host = await TelemetryTestHost.StartAsync();

        ActivityTraceId traceId;
        using (var root = DatasetActivitySource.Source.StartActivity("dataset.process"))
        {
            traceId = root!.TraceId;
            root.SetTag("correlation_id", CorrelationId);
            using var child = DatasetActivitySource.Source.StartActivity("dataset.state.write");
            child!.SetTag("correlation_id", "explicit-value");
        }

        SpansOf(host, traceId).Single(s => s.OperationName == "dataset.state.write").GetTagItem("correlation_id")
            .Should().Be("explicit-value");
    }

    [Fact]
    public async Task AGeneratedFallbackCorrelationId_AppearsUnchangedOnChildren()
    {
        await using var host = await TelemetryTestHost.StartAsync();
        var generated = Guid.NewGuid().ToString();

        ActivityTraceId traceId;
        using (var root = DatasetActivitySource.Source.StartActivity("dataset.process"))
        {
            traceId = root!.TraceId;
            root.SetTag("correlation_id", generated);
            using var child = DatasetActivitySource.Source.StartActivity("dataset.adls.read");
        }

        SpansOf(host, traceId).Should().HaveCount(2).And.OnlyContain(s => Tag(s) == generated);
    }
}
