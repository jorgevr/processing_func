using System.Diagnostics;
using DatasetProcessingFunction.Domain.Telemetry;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;

namespace DatasetProcessingFunction.IntegrationTests.Telemetry;

/// <summary>
/// Spec 004 US1/US2: application log lines are exported, once, with the message context and the message's trace.
/// The host is built with the production wiring; an in-memory exporter is appended to see what leaves the process.
/// </summary>
[Collection("Telemetry")]
public sealed class LogExportTests
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private static Dictionary<string, object> MessageScope(string correlationId, string eventId, string messageId) => new()
    {
        ["CorrelationId"] = correlationId,
        ["EventId"] = eventId,
        ["MessageId"] = messageId,
    };

    // ---- US1 ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ALogLine_IsExportedOnce_WithItsSeverityAndText()
    {
        await using var host = await TelemetryTestHost.StartAsync();
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");

        logger.LogInformation("one line for the backend");

        host.Logs.Where(l => l.Body == "one line for the backend").Should().ContainSingle()
            .Which.Level.Should().Be(LogLevel.Information);
    }

    [Fact]
    public async Task EverySeverity_IsExported()
    {
        await using var host = await TelemetryTestHost.StartAsync();
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");

        logger.LogDebug("debug line");
        logger.LogWarning("warning line");
        logger.LogError("error line");

        host.Logs.Select(l => (l.Body, l.Level)).Should().Contain(
        [
            ("debug line", LogLevel.Debug),
            ("warning line", LogLevel.Warning),
            ("error line", LogLevel.Error),
        ]);
    }

    [Fact]
    public async Task ALogLineWithAnException_ExportsTypeMessageAndStack()
    {
        await using var host = await TelemetryTestHost.StartAsync();
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");

        try { throw new InvalidOperationException("boom"); }
        catch (Exception ex) { logger.LogError(ex, "it failed"); }

        var log = host.Logs.Should().ContainSingle(l => l.Body == "it failed").Subject;
        log.ExceptionType.Should().Be(typeof(InvalidOperationException).FullName);
        log.ExceptionMessage.Should().Be("boom");
        log.ExceptionStack.Should().Contain(nameof(ALogLineWithAnException_ExportsTypeMessageAndStack));
    }

    [Fact]
    public async Task ALogLine_WrittenInsideASpan_CarriesThatTraceAndSpanId()
    {
        await using var host = await TelemetryTestHost.StartAsync();
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");
        var parent = new ActivityContext(
            ActivityTraceId.CreateFromString(TraceId), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);

        using var activity = DatasetActivitySource.Source.StartActivity("dataset.process", ActivityKind.Consumer, parent);
        activity.Should().NotBeNull("the production ActivitySource must be sampled by the host's tracer provider");
        logger.LogInformation("inside the request span");

        var log = host.Logs.Should().ContainSingle(l => l.Body == "inside the request span").Subject;
        log.TraceId.ToHexString().Should().Be(TraceId);
        log.SpanId.Should().Be(activity!.SpanId);
    }

    [Fact]
    public async Task OneLogCall_ProducesOneExportedRecord_NotTwo()
    {
        // Guards against WithLogging + Logging.AddOpenTelemetry registering two providers (research R4.2).
        await using var host = await TelemetryTestHost.StartAsync();
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");

        for (var i = 0; i < 5; i++)
            logger.LogInformation("counted line {Index}", i);

        host.Logs.Count(l => l.Body == "counted line {Index}").Should().Be(5);
    }

    [Fact]
    public async Task WithAConnectionString_TheAzureMonitorExporterReceivesTheLogLine_WithItsCorrelationId()
    {
        // The in-memory exporter above is added by the test itself; this is the check that the production
        // registration really adds a log exporter (spec 003 SC-008 gap, finding 4).
        using var ingestion = new LocalIngestionEndpoint();
        await using var host = await TelemetryTestHost.StartAsync(ingestion.ConnectionString);
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");
        const string correlationId = "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99";

        using (logger.BeginScope(MessageScope(correlationId, "evt-1", "msg-1")))
            logger.LogInformation("a line that must reach the backend");
        host.Services.GetRequiredService<LoggerProvider>().ForceFlush(10_000).Should().BeTrue();

        var arrived = await ingestion.WaitForAsync(
            b => b.Contains("a line that must reach the backend") && b.Contains(correlationId),
            TimeSpan.FromSeconds(15));

        arrived.Should().BeTrue(
            "the log line and its CorrelationId scope must be sent to the monitoring backend; bodies seen: {0}",
            string.Join(" | ", ingestion.Bodies.Select(b => b.Length > 200 ? b[..200] : b)));
    }

    // ---- US2 ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AScopedLogLine_ExportsCorrelationEventAndMessageIds()
    {
        await using var host = await TelemetryTestHost.StartAsync();
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");

        using (logger.BeginScope(MessageScope("corr-1", "evt-1", "msg-1")))
            logger.LogInformation("scoped line");

        var log = host.Logs.Should().ContainSingle(l => l.Body == "scoped line").Subject;
        log.ValuesOf("CorrelationId").Should().Contain("corr-1");
        log.ValuesOf("EventId").Should().Contain("evt-1");
        log.ValuesOf("MessageId").Should().Contain("msg-1");
    }

    [Fact]
    public async Task TwoMessagesInSequence_NeverShareIdentifiers()
    {
        await using var host = await TelemetryTestHost.StartAsync();
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");

        using (logger.BeginScope(MessageScope("corr-A", "evt-A", "msg-A")))
            logger.LogInformation("line A");
        using (logger.BeginScope(MessageScope("corr-B", "evt-B", "msg-B")))
            logger.LogInformation("line B");

        host.Logs.Single(l => l.Body == "line A").ValuesOf("CorrelationId").Should().OnlyContain(v => (string?)v == "corr-A");
        host.Logs.Single(l => l.Body == "line B").ValuesOf("CorrelationId").Should().OnlyContain(v => (string?)v == "corr-B");
    }

    [Fact]
    public async Task ConcurrentMessages_NeverShareIdentifiers()
    {
        await using var host = await TelemetryTestHost.StartAsync();
        var factory = host.LoggerFactory;

        var tasks = Enumerable.Range(0, 16).Select(async i =>
        {
            var logger = factory.CreateLogger("DatasetProcessingFunction.Test");
            using (logger.BeginScope(MessageScope($"corr-{i}", $"evt-{i}", $"msg-{i}")))
            {
                await Task.Yield();
                logger.LogInformation("concurrent first {Index}", i);
                await Task.Delay(Random.Shared.Next(1, 15));
                logger.LogInformation("concurrent second {Index}", i);
            }
        });
        await Task.WhenAll(tasks);

        var concurrent = host.Logs.Where(l => l.Body!.StartsWith("concurrent ")).ToList();
        concurrent.Should().HaveCount(32);
        foreach (var log in concurrent)
        {
            var index = log.Attributes["Index"]!;
            log.ValuesOf("CorrelationId").Should().OnlyContain(v => (string?)v == $"corr-{index}");
            log.ValuesOf("EventId").Should().OnlyContain(v => (string?)v == $"evt-{index}");
            log.ValuesOf("MessageId").Should().OnlyContain(v => (string?)v == $"msg-{index}");
        }
    }

    [Fact]
    public async Task ALogLineOutsideAnyScope_ExportsWithoutMessageIdentifiers()
    {
        await using var host = await TelemetryTestHost.StartAsync();
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");

        logger.LogInformation("host start-up line");

        var log = host.Logs.Should().ContainSingle(l => l.Body == "host start-up line").Subject;
        log.ValuesOf("CorrelationId").Should().BeEmpty();
        log.ValuesOf("EventId").Should().BeEmpty();
        log.ValuesOf("MessageId").Should().BeEmpty();
    }

    [Fact]
    public async Task NestedScopes_AsInProduction_ExportOnceWithOneCorrelationValue()
    {
        // ProcessDatasetFunction opens CorrelationId+EventId+MessageId; the handler opens CorrelationId again.
        await using var host = await TelemetryTestHost.StartAsync();
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");

        using (logger.BeginScope(MessageScope("corr-N", "evt-N", "msg-N")))
        using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = "corr-N" }))
            logger.LogInformation("nested line");

        var log = host.Logs.Should().ContainSingle(l => l.Body == "nested line").Subject;
        log.ValuesOf("CorrelationId").Should().OnlyContain(v => (string?)v == "corr-N");
        log.ValuesOf("EventId").Should().ContainSingle().Which.Should().Be("evt-N");
    }
}
