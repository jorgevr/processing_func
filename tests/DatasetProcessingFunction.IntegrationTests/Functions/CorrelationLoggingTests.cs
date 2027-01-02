using System.Text;
using System.Text.RegularExpressions;
using Azure.Messaging.ServiceBus;
using DatasetProcessingFunction.Application.Commands;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Functions;
using DatasetProcessingFunction.Infrastructure.Contracts;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Azure.Functions.Worker;
using Moq;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace DatasetProcessingFunction.IntegrationTests.Functions;

/// <summary>
/// T049 / T054 (R3.8): every log line the function and the handler emit for one message carries that message's
/// <c>correlation_id</c>, both through a plain scope-capturing logger and through the OpenTelemetry logging
/// pipeline (research finding A6: scopes only reach exporters when <c>IncludeScopes</c> is on).
/// </summary>
[Collection("Telemetry")]
public sealed class CorrelationLoggingTests
{
    private const string CorrelationId = "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99";
    private const string EventId = "3f2a7c58-9b1e-4d0a-8f6c-2e5b1a7d9c04";
    private const string FirstLine = "Processing message";

    private static readonly string Envelope = $$"""
        {
          "specversion": "1.0",
          "type": "solar.pvdaq.dataset.available.v1",
          "source": "/energy-ingestion-boundary/pvdaq",
          "id": "{{EventId}}",
          "time": "2026-09-24T06:12:41.884213+00:00",
          "datacontenttype": "application/json",
          "dataschema": "https://github.com/jorgevr/anomalIA-app/contracts/dataset-available.v1.json",
          "tenant_id": "anomalia-dev",
          "source_vendor": "PVDAQ",
          "schema_version": "v1",
          "mapping_version": "unknown",
          "correlation_id": "{{CorrelationId}}",
          "ingestion_timestamp": "2026-09-24T06:12:41.884213+00:00",
          "traceparent": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
          "data": {
            "site_id": 9068,
            "category": "ac_power",
            "file_format": "csv",
            "storage_path": "http://127.0.0.1:10000/devstoreaccount1/bronze/source=pvdaq/dataset=9068_ac_power/ingestion_date=2026-09-24/9068_ac_power_v1.csv",
            "version": 1,
            "ingestion_id": "{{CorrelationId}}",
            "source_url": "https://oedi-data-lake.s3.amazonaws.com/pvdaq/9068_ac_power_data.csv",
            "file_size": 1048576,
            "file_hash": "1d4b479980b6a38bd006688e33f804f3f7bcb48ad273a3a4e99e1703e50cbb87"
          }
        }
        """;

    private sealed record Line(string Category, string Message, Dictionary<string, object?> Scope);

    private sealed class CapturingProvider : ILoggerProvider, ISupportExternalScope, ILogger
    {
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();
        public List<Line> Lines { get; private init; } = [];
        private string _category = "";

        public ILogger CreateLogger(string categoryName) => new CapturingProvider { _scopes = _scopes, _category = categoryName, Lines = Lines };
        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _scopes.Push(state);
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var scope = new Dictionary<string, object?>();
            _scopes.ForEachScope((s, d) =>
            {
                if (s is IEnumerable<KeyValuePair<string, object>> kvps)
                    foreach (var kv in kvps) d[kv.Key] = kv.Value;
            }, scope);
            lock (Lines) Lines.Add(new Line(_category, formatter(state, exception), scope));
        }

        public void Dispose() { }
    }

    private sealed class CaptureProcessor(List<Line> sink) : BaseProcessor<LogRecord>
    {
        public override void OnEnd(LogRecord data)
        {
            var scope = new Dictionary<string, object?>();
            data.ForEachScope((s, d) =>
            {
                foreach (var kv in s) d[kv.Key] = kv.Value;
            }, scope);
            lock (sink) sink.Add(new Line(data.CategoryName ?? "", data.FormattedMessage ?? data.Body ?? "", scope));
        }
    }

    private static VendorSchemaMapping Mapping() => new()
    {
        VendorId = "PVDAQ",
        SchemaVersion = "v1",
        Delimiter = ',',
        Encoding = "UTF-8",
        ColumnMappings =
        [
            new ColumnMapping("ts", "timestamp", "datetime", null),
            new ColumnMapping("sid", "site_id", "string", null),
            new ColumnMapping("pwr_kw", "power_w", "decimal", "kw_to_w")
        ],
        RequiredFields = ["ts", "sid"]
    };

    private static async Task RunOneMessageAsync(ILoggerFactory loggers, string csv)
    {
        var reader = new Mock<IDatasetReader>();
        reader.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes(csv)));
        var registry = new Mock<ISchemaRegistry>();
        registry.Setup(r => r.GetAsync("PVDAQ", "v1", It.IsAny<CancellationToken>())).ReturnsAsync(Mapping());
        var silver = new Mock<ISilverWriter>();
        silver.Setup(w => w.WriteAsync(It.IsAny<DatasetProcessingFunction.Domain.ValueObjects.SourceIdentity>(), It.IsAny<IReadOnlyList<DatasetProcessingFunction.Domain.ValueObjects.DataDatePartition>>(),
                It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SilverWriteResult(new Uri("http://127.0.0.1:10000/devstoreaccount1/silver/x"), [], 0));
        var quarantine = new Mock<IQuarantineWriter>();
        quarantine.Setup(q => q.Prepare(It.IsAny<QuarantineRequest>()))
            .Returns((QuarantineRequest r) => new PreparedQuarantine(r.Source, r.Version, r.Scope, "{}", r.Data));
        quarantine.Setup(q => q.WriteAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QuarantineWriteResult(new Uri("http://127.0.0.1:10000/devstoreaccount1/quarantine/x/reason.json")));
        var metrics = new Mock<IProcessingMetricsEmitter>();

        var handler = new ProcessDatasetCommandHandler(
            reader.Object, silver.Object, quarantine.Object, registry.Object, new CapturingValidatedPublisher(),
            new CsvParserService(), new SchemaTransformer(), new DataQualityValidator(), new RecordEnricher(),
            metrics.Object, TestQuality.Writer(), new QualityAssessor(), new InMemoryProcessingStateStore(), loggers.CreateLogger<ProcessDatasetCommandHandler>());

        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<ProcessDatasetCommand>(), It.IsAny<CancellationToken>()))
            .Returns((ProcessDatasetCommand c, CancellationToken t) => handler.Handle(c, t).ContinueWith(x => x.Result, t));

        var function = new ProcessDatasetFunction(
            mediator.Object, new DatasetAvailableEventValidator(),
            Mock.Of<DatasetProcessingFunction.Application.Interfaces.ISourceBusyRescheduler>(),
            Microsoft.Extensions.Options.Options.Create(new DatasetProcessingFunction.Infrastructure.Configuration.ProcessingStateSettings()), loggers.CreateLogger<ProcessDatasetFunction>());
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: new BinaryData(Encoding.UTF8.GetBytes(Envelope)), messageId: "msg-1");

        await function.RunAsync(message, new Mock<ServiceBusMessageActions>().Object, CancellationToken.None);
    }

    private static void AssertEveryLineCarriesCorrelation(List<Line> lines)
    {
        lines.Should().Contain(l => l.Category.EndsWith(nameof(ProcessDatasetFunction)));
        lines.Should().Contain(l => l.Category.EndsWith(nameof(ProcessDatasetCommandHandler)));

        // D11: lines logged before the envelope validates cannot carry a validated correlation_id.
        var afterValidation = lines.Where(l => !l.Message.StartsWith(FirstLine, StringComparison.Ordinal)).ToList();
        afterValidation.Should().NotBeEmpty();
        foreach (var line in afterValidation)
        {
            line.Scope.Should().ContainKey("CorrelationId", $"'{line.Message}' must carry the correlation id");
            line.Scope["CorrelationId"].Should().Be(CorrelationId, $"'{line.Message}' must carry the message's id");
        }

        // The function's lines also carry the event and broker message ids.
        foreach (var line in afterValidation.Where(l => l.Category.EndsWith(nameof(ProcessDatasetFunction))))
        {
            line.Scope["EventId"].Should().Be(EventId);
            line.Scope["MessageId"].Should().Be("msg-1");
        }
    }

    // An empty dataset makes the handler log (file-level quarantine) as well as the function.
    private const string EmptyCsv = "ts,sid,pwr_kw\n";

    [Fact]
    public async Task EveryLine_CarriesTheMessageCorrelationId_InAScopeCapturingLogger()
    {
        var provider = new CapturingProvider();
        using var loggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(provider));

        await RunOneMessageAsync(loggers, EmptyCsv);

        AssertEveryLineCarriesCorrelation(provider.Lines);
    }

    [Fact]
    public async Task EveryLine_CarriesTheMessageCorrelationId_ThroughTheOpenTelemetryPipeline()
    {
        var exported = new List<Line>();
        using var loggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddOpenTelemetry(o =>
        {
            o.IncludeScopes = true; // same switch Program.cs sets (T054)
            o.IncludeFormattedMessage = true;
            o.AddProcessor(new CaptureProcessor(exported));
        }));

        await RunOneMessageAsync(loggers, EmptyCsv);

        AssertEveryLineCarriesCorrelation(exported);
    }

    [Fact]
    public async Task EveryLine_CarriesTheMessageIds_ThroughTheProductionTelemetryWiring()
    {
        // Spec 004 T014: same assertions, but the pipeline is AddProcessingLogging/AddProcessingTelemetry as in Program.cs.
        await using var host = await Telemetry.TelemetryTestHost.StartAsync();

        await RunOneMessageAsync(host.LoggerFactory, EmptyCsv);

        var lines = host.Logs
            .Where(l => l.Category is not null &&
                        (l.Category.EndsWith(nameof(ProcessDatasetFunction)) || l.Category.EndsWith(nameof(ProcessDatasetCommandHandler))))
            .ToList();
        lines.Should().Contain(l => l.Category!.EndsWith(nameof(ProcessDatasetFunction)));
        lines.Should().Contain(l => l.Category!.EndsWith(nameof(ProcessDatasetCommandHandler)));

        // D11: lines logged before the envelope validates cannot carry a validated correlation_id.
        var afterValidation = lines.Where(l => l.Body is null || !l.Body.StartsWith(FirstLine, StringComparison.Ordinal)).ToList();
        afterValidation.Should().NotBeEmpty();
        foreach (var line in afterValidation)
            line.ValuesOf("CorrelationId").Should().NotBeEmpty($"'{line.Body}' must carry the correlation id")
                .And.OnlyContain(v => (string?)v == CorrelationId);

        foreach (var line in afterValidation.Where(l => l.Category!.EndsWith(nameof(ProcessDatasetFunction))))
        {
            line.ValuesOf("EventId").Should().Contain(EventId);
            line.ValuesOf("MessageId").Should().Contain("msg-1");
        }
    }

    [Fact]
    public async Task OpenTelemetryPipeline_WithoutIncludeScopes_DropsTheCorrelationId()
    {
        var exported = new List<Line>();
        using var loggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddOpenTelemetry(o =>
        {
            o.IncludeScopes = false;
            o.AddProcessor(new CaptureProcessor(exported));
        }));

        await RunOneMessageAsync(loggers, EmptyCsv);

        exported.Should().NotBeEmpty().And.OnlyContain(l => !l.Scope.ContainsKey("CorrelationId"));
    }

    [Fact]
    public void Program_EnablesScopesOnTheOpenTelemetryLoggerProvider()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DatasetProcessingFunction.slnx")))
            dir = dir.Parent;
        dir.Should().NotBeNull("the repo root holds the solution file");

        // Spec 004: the wiring moved from Program.cs to TelemetryRegistration.cs; Program.cs must still call it.
        var functionDir = Path.Combine(dir!.FullName, "src", "DatasetProcessingFunction");
        var program = File.ReadAllText(Path.Combine(functionDir, "Program.cs"));
        var registration = File.ReadAllText(Path.Combine(functionDir, "Telemetry", "TelemetryRegistration.cs"));

        program.Should().Contain("AddProcessingLogging()", "Program.cs must wire the OpenTelemetry logger provider");
        Regex.IsMatch(registration, @"Logging\s*\.AddOpenTelemetry\([^;]*IncludeScopes\s*=\s*true", RegexOptions.Singleline | RegexOptions.IgnoreCase)
            .Should().BeTrue("the logging registration must enable scopes on the OpenTelemetry logger provider (research finding A6)");
    }
}
