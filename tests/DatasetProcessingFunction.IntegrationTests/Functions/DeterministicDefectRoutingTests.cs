using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using DatasetProcessingFunction.Application.Commands;
using DatasetProcessingFunction.Application.Events;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Domain.ValueObjects;
using DatasetProcessingFunction.Functions;
using DatasetProcessingFunction.Infrastructure.Contracts;
using DatasetProcessingFunction.Infrastructure.Messaging;
using FluentAssertions;
using MediatR;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DatasetProcessingFunction.IntegrationTests.Functions;

/// <summary>
/// T094 (R3.4, R3.2, R3.3, R3.9): the deterministic defects of this story are dead-lettered at once with their
/// own reason and a JSON detail, never retried, and leave nothing in silver, quarantine or quality. Real
/// function and real handler; only the ports are fakes, writing into one list so "nothing
/// written" is an assertion on a single place.
/// </summary>
[Collection(ProcessWideMetricsCollection.Name)]
public sealed class DeterministicDefectRoutingTests
{
    private const string EventId = "3f2a7c58-9b1e-4d0a-8f6c-2e5b1a7d9c04";

    private const string Envelope = """
        {
          "specversion": "1.0",
          "type": "solar.pvdaq.dataset.available.v1",
          "source": "/energy-ingestion-boundary/pvdaq",
          "id": "3f2a7c58-9b1e-4d0a-8f6c-2e5b1a7d9c04",
          "time": "2026-09-24T06:12:41.884213+00:00",
          "datacontenttype": "application/json",
          "dataschema": "https://github.com/jorgevr/anomalIA-app/contracts/dataset-available.v1.json",
          "tenant_id": "anomalia-dev",
          "source_vendor": "PVDAQ",
          "schema_version": "v1",
          "mapping_version": "unknown",
          "correlation_id": "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99",
          "ingestion_timestamp": "2026-09-24T06:12:41.884213+00:00",
          "traceparent": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
          "data": {
            "site_id": 9068,
            "category": "ac_power",
            "file_format": "csv",
            "storage_path": "http://127.0.0.1:10000/devstoreaccount1/bronze/9068_ac_power_v1.csv",
            "version": 1,
            "ingestion_id": "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99",
            "source_url": "https://oedi-data-lake.s3.amazonaws.com/pvdaq/9068_OEDI/data/9068_ac_power_data.csv",
            "file_size": 1048576,
            "file_hash": "1d4b479980b6a38bd006688e33f804f3f7bcb48ad273a3a4e99e1703e50cbb87"
          }
        }
        """;

    private const string Csv = "ts,sid,pwr_kw\n2026-03-15T10:00:00Z,s,1\n2026-03-15T10:01:00Z,s,2\n2026-03-15T10:02:00Z,s,abc\n";

    private readonly List<string> _written = [];
    private readonly Mock<IDatasetReader> _reader = new();
    private readonly Mock<ISilverWriter> _silver = new();
    private readonly Mock<IQuarantineWriter> _quarantine = new();
    private readonly Mock<ISchemaRegistry> _registry = new();
    private readonly Mock<ServiceBusMessageActions> _actions = new();
    private readonly List<(string Reason, string Detail)> _deadLetters = [];

    public DeterministicDefectRoutingTests()
    {
        _registry.Setup(r => r.GetAsync("PVDAQ", "v1", It.IsAny<CancellationToken>())).ReturnsAsync(new VendorSchemaMapping
        {
            VendorId = "PVDAQ",
            SchemaVersion = "v1",
            ColumnMappings =
            [
                new ColumnMapping("ts", "timestamp", "datetime", null),
                new ColumnMapping("sid", "site_id", "string", null),
                new ColumnMapping("pwr_kw", "power_w", "decimal", "kw_to_w"),
            ],
            RequiredFields = ["ts", "sid"],
        });
        _reader.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes(Csv)));

        _silver.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(),
                It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SourceIdentity s, IReadOnlyList<DataDatePartition> p, IReadOnlyList<DateOnly> _, VendorSchemaMapping _, CancellationToken _) =>
            {
                _written.Add($"silver/{s.DatasetId}/part.parquet");
                return new SilverWriteResult(new Uri("https://x/silver/9068_ac_power/"), [], 0);
            });
        _quarantine.Setup(q => q.PrepareRows(It.IsAny<RowQuarantineRequest>()))
            .Returns((RowQuarantineRequest r) =>
                new PreparedQuarantine(r.Source, r.Version, QuarantineScope.Row, "{}", new byte[] { 1 }));
        _quarantine.Setup(q => q.WriteRowsAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PreparedQuarantine _, CancellationToken _) =>
            {
                _written.Add("quarantine/9068_ac_power/rows.csv");
                return new QuarantineWriteResult(new Uri("https://x/quarantine/reason.json"));
            });

        _actions.Setup(a => a.DeadLetterMessageAsync(
                It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<Dictionary<string, object>>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((ServiceBusReceivedMessage _, Dictionary<string, object>? _, string reason, string detail, CancellationToken _) =>
                _deadLetters.Add((reason, detail)))
            .Returns(Task.CompletedTask);
    }

    private sealed class DroppingValidator : DataQualityValidator
    {
        public override ValidationResult Validate(IReadOnlyList<RawRecord> records, VendorSchemaMapping mapping)
        {
            var real = base.Validate(records, mapping);
            return real with { Accepted = real.Accepted.Skip(1).ToList() };
        }
    }

    private readonly CapturingValidatedPublisher _publisher = new();

    private ProcessDatasetFunction BuildFunction(
        DataQualityValidator validator, IQualityRecordWriter? quality = null, IDatasetValidatedPublisher? publisher = null)
    {
        var handler = new ProcessDatasetCommandHandler(
            _reader.Object, _silver.Object, _quarantine.Object, _registry.Object, publisher ?? _publisher,
            new CsvParserService(), new SchemaTransformer(), validator, new RecordEnricher(),
            Mock.Of<IProcessingMetricsEmitter>(), quality ?? TestQuality.Writer(), new QualityAssessor(), new InMemoryProcessingStateStore(), NullLogger<ProcessDatasetCommandHandler>.Instance);
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<ProcessDatasetCommand>(), It.IsAny<CancellationToken>()))
            .Returns((ProcessDatasetCommand c, CancellationToken t) => handler.Handle(c, t));
        return new ProcessDatasetFunction(
            mediator.Object, new DatasetAvailableEventValidator(),
            Mock.Of<DatasetProcessingFunction.Application.Interfaces.ISourceBusyRescheduler>(),
            Microsoft.Extensions.Options.Options.Create(new DatasetProcessingFunction.Infrastructure.Configuration.ProcessingStateSettings()), NullLogger<ProcessDatasetFunction>.Instance);
    }

    private static ServiceBusReceivedMessage Message() =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: new BinaryData(Encoding.UTF8.GetBytes(Envelope)),
            messageId: Guid.NewGuid().ToString(),
            deliveryCount: 1);

    private static (Func<IReadOnlyDictionary<string, long>> Snapshot, IDisposable Listener) CountDeadLetters()
    {
        var counts = new Dictionary<string, long>();
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "dead_letters_by_reason") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "reason")
                {
                    var reason = tag.Value?.ToString() ?? "";
                    lock (counts) counts[reason] = counts.GetValueOrDefault(reason) + value;
                }
        });
        listener.Start();
        return (() => { lock (counts) return new Dictionary<string, long>(counts); }, listener);
    }

    private void AssertDeadLetteredAtOnce(string reason)
    {
        _deadLetters.Should().ContainSingle().Which.Reason.Should().Be(reason);
        _actions.Verify(a => a.CompleteMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<CancellationToken>()), Times.Never);
        _actions.Verify(a => a.AbandonMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()), Times.Never);
        _written.Should().BeEmpty("nothing is written to silver, quarantine or quality");
    }

    [Fact]
    public async Task ReconciliationMismatch_IsDeadLetteredAtOnce_WithCountsInTheDetail_AndTheCounterIncrements()
    {
        var (snapshot, listener) = CountDeadLetters();
        using var _ = listener;

        await BuildFunction(new DroppingValidator()).RunAsync(Message(), _actions.Object, CancellationToken.None);

        AssertDeadLetteredAtOnce("InvariantViolation");
        using var detail = JsonDocument.Parse(_deadLetters[0].Detail);
        var root = detail.RootElement;
        root.GetProperty("error_type").GetString().Should().Be("InvariantViolation");
        root.GetProperty("dataset_id").GetString().Should().Be("9068_ac_power");
        root.GetProperty("event_id").GetString().Should().Be(EventId);
        root.GetProperty("cause").GetString().Should().Contain("do not reconcile");
        var counts = root.GetProperty("counts");
        counts.GetProperty("source_rows").GetInt32().Should().Be(3);
        counts.GetProperty("accepted").GetInt32().Should().Be(1);
        counts.GetProperty("rejected").GetInt32().Should().Be(1);
        counts.GetProperty("identical_duplicates").GetInt32().Should().Be(0);
        snapshot().Should().ContainKey("InvariantViolation").WhoseValue.Should().Be(1);
    }

    [Fact]
    public async Task ContractInvalidReasonJson_IsDeadLetteredAtOnce_WithErrorsInTheDetail_AndTheCounterIncrements()
    {
        _quarantine.Setup(q => q.PrepareRows(It.IsAny<RowQuarantineRequest>()))
            .Throws(new QuarantineRecordInvalidException(["traceparent: pattern mismatch"]));
        var (snapshot, listener) = CountDeadLetters();
        using var _ = listener;

        await BuildFunction(new DataQualityValidator()).RunAsync(Message(), _actions.Object, CancellationToken.None);

        AssertDeadLetteredAtOnce("QuarantineRecordInvalid");
        using var detail = JsonDocument.Parse(_deadLetters[0].Detail);
        var root = detail.RootElement;
        root.GetProperty("error_type").GetString().Should().Be("QuarantineRecordInvalid");
        root.GetProperty("dataset_id").GetString().Should().Be("9068_ac_power");
        root.GetProperty("event_id").GetString().Should().Be(EventId);
        root.GetProperty("cause").GetString().Should().Contain("quarantine-record.v1");
        root.GetProperty("errors")[0].GetString().Should().Contain("traceparent");
        snapshot().Should().ContainKey("QuarantineRecordInvalid").WhoseValue.Should().Be(1);
    }

    // T098 (R3.9): the two deterministic defects of the validated-event story.
    [Fact]
    public async Task SchemaInvalidQualityRecord_IsDeadLetteredAtOnce_NothingWrittenOrPublished_AndTheCounterIncrements()
    {
        var quality = new Mock<IQualityRecordWriter>();
        quality.Setup(q => q.Prepare(It.IsAny<QualityAssessment>()))
            .Throws(new QualityRecordInvalidException(["series[0].series_id: required"]));
        var (snapshot, listener) = CountDeadLetters();
        using var _ = listener;

        await BuildFunction(new DataQualityValidator(), quality.Object).RunAsync(Message(), _actions.Object, CancellationToken.None);

        AssertDeadLetteredAtOnce("QualityRecordInvalid");
        AssertDetailNamesDatasetEventAndCause("QualityRecordInvalid");
        _publisher.Published.Should().BeEmpty();
        quality.Verify(q => q.WriteAsync(It.IsAny<PreparedQualityRecord>(), It.IsAny<CancellationToken>()), Times.Never);
        snapshot().Should().ContainKey("QualityRecordInvalid").WhoseValue.Should().Be(1);
    }

    [Fact]
    public async Task ContractInvalidOutboundEvent_IsDeadLetteredAtOnce_NothingWrittenOrPublished_AndTheCounterIncrements()
    {
        var sender = new Mock<ServiceBusSender>();
        var publisher = new ServiceBusDatasetValidatedPublisher(
            sender.Object, new RejectingValidator(), NullLogger<ServiceBusDatasetValidatedPublisher>.Instance);
        var (snapshot, listener) = CountDeadLetters();
        using var _ = listener;

        await BuildFunction(new DataQualityValidator(), publisher: publisher)
            .RunAsync(Message(), _actions.Object, CancellationToken.None);

        AssertDeadLetteredAtOnce("OutboundEventInvalid");
        AssertDetailNamesDatasetEventAndCause("OutboundEventInvalid");
        sender.Verify(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()), Times.Never);
        snapshot().Should().ContainKey("OutboundEventInvalid").WhoseValue.Should().Be(1);
    }

    private void AssertDetailNamesDatasetEventAndCause(string reason)
    {
        using var detail = JsonDocument.Parse(_deadLetters[0].Detail);
        var root = detail.RootElement;
        root.GetProperty("error_type").GetString().Should().Be(reason);
        root.GetProperty("dataset_id").GetString().Should().Be("9068_ac_power");
        root.GetProperty("event_id").GetString().Should().Be(EventId);
        root.GetProperty("cause").GetString().Should().NotBeNullOrWhiteSpace();
    }

    private sealed class RejectingValidator : IContractValidator
    {
        public string SchemaId => "test";
        public ContractValidationResult Validate(string rawJson) => ContractValidationResult.Invalid(["data.silver_path: rejected by test"]);
    }

    [Fact]
    public async Task GenuinelyUnknownException_IsStillRethrown_NeitherCompletedNorDeadLettered_AndNotCounted()
    {
        _quarantine.Setup(q => q.PrepareRows(It.IsAny<RowQuarantineRequest>()))
            .Throws(new InvalidOperationException("boom"));
        var (snapshot, listener) = CountDeadLetters();
        using var _ = listener;

        var act = () => BuildFunction(new DataQualityValidator())
            .RunAsync(Message(), _actions.Object, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _deadLetters.Should().BeEmpty();
        _actions.Verify(a => a.CompleteMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<CancellationToken>()), Times.Never);
        snapshot().Should().BeEmpty();
    }
}
