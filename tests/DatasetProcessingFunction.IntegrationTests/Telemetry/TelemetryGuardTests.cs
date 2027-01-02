using System.Diagnostics;
using DatasetProcessingFunction.Domain.Telemetry;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace DatasetProcessingFunction.IntegrationTests.Telemetry;

/// <summary>Spec 004 US4: export is off without configuration, and export problems never reach the caller.</summary>
[Collection("Telemetry")]
public sealed class TelemetryGuardTests
{
    private const string UnreachableConnectionString =
        "InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=http://127.0.0.1:1/";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task WithoutAConnectionString_AzureExportIsOff_AndLoggingAndSpansStillWork(string? connectionString)
    {
        await using var host = await TelemetryTestHost.StartAsync(connectionString ?? "");
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");

        var act = () =>
        {
            logger.LogInformation("quiet line");
            using var span = DatasetActivitySource.Source.StartActivity("dataset.process");
        };

        act.Should().NotThrow();
        host.ExportState.AzureExportEnabled.Should().BeFalse();
        host.Logs.Should().ContainSingle(l => l.Body == "quiet line");
    }

    [Fact]
    public async Task WithAConnectionString_AzureExportIsOn()
    {
        await using var host = await TelemetryTestHost.StartAsync(UnreachableConnectionString);

        host.ExportState.AzureExportEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task AnUnreachableBackend_NeverThrowsOrBlocksTheCaller()
    {
        var sw = Stopwatch.StartNew();
        var host = await TelemetryTestHost.StartAsync(UnreachableConnectionString);
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");

        var act = () =>
        {
            for (var i = 0; i < 100; i++)
                logger.LogInformation("line {Index} for an unreachable backend", i);
            using var span = DatasetActivitySource.Source.StartActivity("dataset.process");
        };
        act.Should().NotThrow();
        var callerTime = sw.Elapsed;

        var dispose = async () => await host.DisposeAsync();
        await dispose.Should().NotThrowAsync();

        callerTime.Should().BeLessThan(TimeSpan.FromSeconds(5), "export runs on a background thread");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30), "shutdown must not hang on an unreachable backend");
    }

    [Fact]
    public async Task ALineLoggedJustBeforeShutdown_IsFlushedToTheAzureMonitorExporter()
    {
        // No ForceFlush here: disposing the host must flush the batch (FR-009).
        using var ingestion = new LocalIngestionEndpoint();
        var host = await TelemetryTestHost.StartAsync(ingestion.ConnectionString);
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");
        logger.LogInformation("final line before the host stops");

        await host.DisposeAsync();

        (await ingestion.WaitForAsync(b => b.Contains("final line before the host stops"), TimeSpan.FromSeconds(15)))
            .Should().BeTrue("pending log records are flushed when the host shuts down");
    }

    [Fact]
    public async Task ALineLoggedJustBeforeShutdown_IsFlushedToTheExporters()
    {
        var host = await TelemetryTestHost.StartAsync();
        var logger = host.LoggerFactory.CreateLogger("DatasetProcessingFunction.Test");
        logger.LogInformation("last line before shutdown");

        var logs = host.Logs;
        await host.DisposeAsync();

        logs.Should().Contain(l => l.Body == "last line before shutdown");
        host.Logs.Should().Contain(l => l.Body == "last line before shutdown");
    }
}
