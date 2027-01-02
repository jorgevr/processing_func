using Azure.Monitor.OpenTelemetry.Exporter;
using DatasetProcessingFunction.Domain.Telemetry;
using DatasetProcessingFunction.Infrastructure.Telemetry;
using Microsoft.Azure.Functions.Worker.OpenTelemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace DatasetProcessingFunction.Telemetry;

/// <summary>Whether the Azure Monitor exporters were registered (spec 004 FR-007).</summary>
public sealed record TelemetryExportState(bool AzureExportEnabled);

/// <summary>
/// OpenTelemetry wiring for traces, metrics and logs (spec 004). Exporter-only path: no Azure Monitor AspNetCore
/// distro and no console exporter (constitution IX). Azure Monitor exporters are registered only when
/// <c>APPLICATIONINSIGHTS_CONNECTION_STRING</c> is non-blank.
/// </summary>
public static class TelemetryRegistration
{
    public const string ConnectionStringSetting = "APPLICATIONINSIGHTS_CONNECTION_STRING";

    /// <summary>
    /// R3.8 (research A6): scopes (CorrelationId, EventId, MessageId) only reach OpenTelemetry log records when
    /// the provider is told to include them.
    /// </summary>
    public static ILoggingBuilder AddProcessingLogging(this ILoggingBuilder logging) =>
        logging.AddOpenTelemetry(o => o.IncludeScopes = true);

    public static IServiceCollection AddProcessingTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration[ConnectionStringSetting];
        var exportEnabled = !string.IsNullOrWhiteSpace(connectionString);

        services.TryAddSingleton(new TelemetryExportState(exportEnabled));

        services.AddOpenTelemetry()
            .WithTracing(tracing =>
            {
                tracing.AddSource(DatasetActivitySource.Source.Name);
                // Before any exporter so exported spans already carry the tag (spec 004 FR-010).
                tracing.AddProcessor<CorrelationIdSpanProcessor>();
                if (exportEnabled)
                    tracing.AddAzureMonitorTraceExporter(o => o.ConnectionString = connectionString);
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(ProcessingMetricsEmitter.MeterName);
                if (exportEnabled)
                    metrics.AddAzureMonitorMetricExporter(o => o.ConnectionString = connectionString);
            })
            .WithLogging(logging =>
            {
                // Spec 004 / spec 003 SC-008: without a log exporter the records (and their CorrelationId scope) are dropped.
                if (exportEnabled)
                    logging.AddAzureMonitorLogExporter(o => o.ConnectionString = connectionString);
            })
            .UseFunctionsWorkerDefaults();

        return services;
    }
}
