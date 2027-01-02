using System.Diagnostics;
using DatasetProcessingFunction.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace DatasetProcessingFunction.IntegrationTests.Telemetry;

/// <summary>One exported log record, copied at export time (the SDK pools and reuses <see cref="LogRecord"/>).</summary>
internal sealed record ExportedLog(
    LogLevel Level,
    string? Category,
    string? Body,
    IReadOnlyDictionary<string, object?> Attributes,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Scopes,
    ActivityTraceId TraceId,
    ActivitySpanId SpanId,
    string? ExceptionType,
    string? ExceptionMessage,
    string? ExceptionStack)
{
    /// <summary>Every value for <paramref name="key"/>, from attributes and from all scopes.</summary>
    public IReadOnlyList<object?> ValuesOf(string key)
    {
        var values = new List<object?>();
        if (Attributes.TryGetValue(key, out var a)) values.Add(a);
        foreach (var scope in Scopes)
            if (scope.TryGetValue(key, out var s)) values.Add(s);
        return values;
    }
}

internal sealed class CapturingLogExporter : BaseExporter<LogRecord>
{
    private readonly object _gate = new();
    private readonly List<ExportedLog> _logs = [];

    public IReadOnlyList<ExportedLog> Logs
    {
        get { lock (_gate) return _logs.ToArray(); }
    }

    public override ExportResult Export(in Batch<LogRecord> batch)
    {
        foreach (var record in batch)
        {
            var attributes = new Dictionary<string, object?>();
            if (record.Attributes is not null)
                foreach (var kv in record.Attributes)
                    attributes[kv.Key] = kv.Value;

            var scopes = new List<IReadOnlyDictionary<string, object?>>();
            record.ForEachScope(static (scope, list) =>
            {
                var d = new Dictionary<string, object?>();
                foreach (var kv in scope)
                    d[kv.Key] = kv.Value;
                list.Add(d);
            }, scopes);

#pragma warning disable CS0618 // LogRecord.Exception: the Azure Monitor exporter reads the same property
            var exception = record.Exception;
#pragma warning restore CS0618

            var entry = new ExportedLog(
                record.LogLevel, record.CategoryName, record.Body, attributes, scopes,
                record.TraceId, record.SpanId, exception?.GetType().FullName, exception?.Message, exception?.ToString());
            lock (_gate) _logs.Add(entry);
        }

        return ExportResult.Success;
    }
}

/// <summary>
/// Builds a host with the production telemetry wiring (<c>AddProcessingLogging</c> + <c>AddProcessingTelemetry</c>) and
/// appends in-memory exporters, so tests see exactly what would be exported (spec 004).
/// </summary>
internal sealed class TelemetryTestHost : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly CapturingLogExporter _logExporter;
    private readonly List<Activity> _spans;

    private TelemetryTestHost(IHost host, CapturingLogExporter logExporter, List<Activity> spans)
    {
        _host = host;
        _logExporter = logExporter;
        _spans = spans;
    }

    public static async Task<TelemetryTestHost> StartAsync(
        string? connectionString = null,
        Action<ILoggingBuilder>? configureLogging = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);

        var settings = new Dictionary<string, string?>();
        if (connectionString is not null)
            settings[TelemetryRegistration.ConnectionStringSetting] = connectionString;
        builder.Configuration.AddInMemoryCollection(settings);

        builder.Logging.AddProcessingLogging();
        configureLogging?.Invoke(builder.Logging);
        builder.Services.AddProcessingTelemetry(builder.Configuration);

        var logExporter = new CapturingLogExporter();
        var spans = new List<Activity>();
        // Same OpenTelemetry builder, appended after the production registrations.
        builder.Services.AddOpenTelemetry()
            .WithLogging(l => l.AddProcessor(new SimpleLogRecordExportProcessor(logExporter)))
            .WithTracing(t => t.AddInMemoryExporter(spans));

        var host = builder.Build();
        await host.StartAsync();
        return new TelemetryTestHost(host, logExporter, spans);
    }

    public IServiceProvider Services => _host.Services;

    public ILoggerFactory LoggerFactory => _host.Services.GetRequiredService<ILoggerFactory>();

    public TelemetryExportState ExportState => _host.Services.GetRequiredService<TelemetryExportState>();

    public IReadOnlyList<ExportedLog> Logs => _logExporter.Logs;

    public IReadOnlyList<Activity> Spans
    {
        get
        {
            _host.Services.GetRequiredService<TracerProvider>().ForceFlush();
            lock (_spans) return _spans.ToArray();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }
}
