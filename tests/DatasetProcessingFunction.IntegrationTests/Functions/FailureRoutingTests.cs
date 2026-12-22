using System.Text;
using System.Text.Json;
using Azure;
using Azure.Messaging.ServiceBus;
using DatasetProcessingFunction.Application.Commands;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Functions;
using DatasetProcessingFunction.Infrastructure.Contracts;
using FluentAssertions;
using MediatR;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DatasetProcessingFunction.IntegrationTests.Functions;

/// <summary>
/// Routing table of <c>contracts/ports.md</c> (spec 003 R3.3): a defect in the message dead-letters and
/// writes nothing to quarantine; a defect in the data quarantines the file and completes the message;
/// anything unrecognised is neither completed nor dead-lettered, so Service Bus redelivers it.
/// Real function, real handler, real envelope validator; only the infrastructure ports are mocked.
/// </summary>
public sealed class FailureRoutingTests
{
    private const string ValidEnvelope = """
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
            "storage_path": "http://127.0.0.1:10000/devstoreaccount1/bronze/source=pvdaq/dataset=9068_ac_power/ingestion_date=2026-09-24/9068_ac_power_v1.csv",
            "version": 1,
            "ingestion_id": "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99",
            "source_url": "https://oedi-data-lake.s3.amazonaws.com/pvdaq/2023-solar-data-prize/9068_OEDI/data/9068_ac_power_data.csv",
            "file_size": 1048576,
            "file_hash": "1d4b479980b6a38bd006688e33f804f3f7bcb48ad273a3a4e99e1703e50cbb87"
          }
        }
        """;

    private const string StoragePath =
        "http://127.0.0.1:10000/devstoreaccount1/bronze/source=pvdaq/dataset=9068_ac_power/ingestion_date=2026-09-24/9068_ac_power_v1.csv";

    private readonly Mock<IDatasetReader> _reader = new();
    private readonly Mock<ISilverWriter> _silver = new();
    private readonly Mock<IQuarantineWriter> _quarantine = new();
    private readonly Mock<ISchemaRegistry> _registry = new();
    private readonly Mock<IMediator> _mediator = new();
    private readonly Mock<ServiceBusMessageActions> _actions = new();

    private readonly List<(string Reason, string Detail)> _deadLetters = [];

    public FailureRoutingTests()
    {
        _registry.Setup(r => r.GetAsync("PVDAQ", "v1", It.IsAny<CancellationToken>())).ReturnsAsync(BuildMapping());
        _quarantine.Setup(q => q.Prepare(It.IsAny<QuarantineRequest>()))
            .Returns((QuarantineRequest r) => new PreparedQuarantine(r.Source, r.Version, r.Scope, "{}", r.Data));
        _quarantine.Setup(q => q.WriteAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QuarantineWriteResult(new Uri("http://127.0.0.1:10000/devstoreaccount1/quarantine/x/reason.json")));
        _actions.Setup(a => a.DeadLetterMessageAsync(
                It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<Dictionary<string, object>>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((ServiceBusReceivedMessage _, Dictionary<string, object>? _, string reason, string detail, CancellationToken _) =>
                _deadLetters.Add((reason, detail)))
            .Returns(Task.CompletedTask);
    }

    private static VendorSchemaMapping BuildMapping() => new()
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

    private ProcessDatasetFunction BuildFunction(bool realHandler = true)
    {
        IMediator mediator = _mediator.Object;
        if (realHandler)
        {
            var handler = new ProcessDatasetCommandHandler(
                _reader.Object, _silver.Object, _quarantine.Object, _registry.Object, new CapturingValidatedPublisher(),
                new CsvParserService(), new SchemaTransformer(), new DataQualityValidator(), new RecordEnricher(),
                Mock.Of<IProcessingMetricsEmitter>(), TestQuality.Writer(), new QualityAssessor(), new InMemoryProcessingStateStore(), NullLogger<ProcessDatasetCommandHandler>.Instance);
            _mediator.Setup(m => m.Send(It.IsAny<ProcessDatasetCommand>(), It.IsAny<CancellationToken>()))
                .Returns((ProcessDatasetCommand c, CancellationToken t) => handler.Handle(c, t));
        }

        return new ProcessDatasetFunction(
            mediator, new DatasetAvailableEventValidator(),
            Mock.Of<DatasetProcessingFunction.Application.Interfaces.ISourceBusyRescheduler>(),
            Microsoft.Extensions.Options.Options.Create(new DatasetProcessingFunction.Infrastructure.Configuration.ProcessingStateSettings()), NullLogger<ProcessDatasetFunction>.Instance);
    }

    private static ServiceBusReceivedMessage BuildMessage(string json) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: new BinaryData(Encoding.UTF8.GetBytes(json)),
            messageId: Guid.NewGuid().ToString());

    private void SetSource(byte[] bytes) =>
        _reader.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(bytes));

    private void AssertDeadLetteredOnly(string reason)
    {
        _deadLetters.Should().ContainSingle().Which.Reason.Should().Be(reason);
        _actions.Verify(a => a.CompleteMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<CancellationToken>()), Times.Never);
        _quarantine.Verify(q => q.Prepare(It.IsAny<QuarantineRequest>()), Times.Never);
        _quarantine.Verify(q => q.WriteAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void AssertQuarantinedAndCompleted(string reasonCode)
    {
        _deadLetters.Should().BeEmpty();
        _actions.Verify(a => a.CompleteMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<CancellationToken>()), Times.Once);
        _quarantine.Verify(q => q.Prepare(It.Is<QuarantineRequest>(r =>
            r.ReasonCode == reasonCode && r.Scope == QuarantineScope.File)), Times.Once);
        _quarantine.Verify(q => q.WriteAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()), Times.Once);
        _silver.VerifyNoOtherCalls();
    }

    private static JsonElement Json(string detail) => JsonDocument.Parse(detail).RootElement;

    // ---- message-level defects: dead-letter, nothing to quarantine (T032 reasons and detail) ----

    [Fact]
    public async Task UnrecognizedEventType_DeadLettersWithTypeAndExpectedInDetail()
    {
        var json = ValidEnvelope.Replace("solar.pvdaq.dataset.available.v1", "some.other.event.v1");

        await BuildFunction().RunAsync(BuildMessage(json), _actions.Object, CancellationToken.None);

        AssertDeadLetteredOnly("UnrecognizedEventType");
        var detail = Json(_deadLetters[0].Detail);
        detail.GetProperty("error_type").GetString().Should().Be("UnrecognizedEventType");
        detail.GetProperty("expected_type").GetString().Should().Be(IDatasetEventValidator.ExpectedType);
        detail.GetProperty("actual_type").GetString().Should().Be("some.other.event.v1");
    }

    [Fact]
    public async Task InvalidEnvelope_DeadLettersWithValidationErrorsInDetail()
    {
        var json = ValidEnvelope.Replace("\"traceparent\":", "\"mapping_hint\": \"auto\", \"traceparent\":");

        await BuildFunction().RunAsync(BuildMessage(json), _actions.Object, CancellationToken.None);

        AssertDeadLetteredOnly("EnvelopeValidationFailed");
        var detail = Json(_deadLetters[0].Detail);
        detail.GetProperty("error_type").GetString().Should().Be("EnvelopeValidationFailed");
        detail.GetProperty("errors").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task NotJson_DeadLettersAsDeserializationFailedWithParserMessage()
    {
        await BuildFunction().RunAsync(BuildMessage("{ not json"), _actions.Object, CancellationToken.None);

        AssertDeadLetteredOnly("DeserializationFailed");
        _deadLetters[0].Detail.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task InvalidStoragePath_DeadLettersWithOffendingPathInDetail()
    {
        // Passes the contract's ^https?://[^ ]+$ pattern but is not an absolute URI.
        var json = ValidEnvelope.Replace(StoragePath, "http://[bad");

        await BuildFunction().RunAsync(BuildMessage(json), _actions.Object, CancellationToken.None);

        AssertDeadLetteredOnly("InvalidStoragePath");
        _deadLetters[0].Detail.Should().Contain("http://[bad");
    }

    [Fact]
    public async Task UnknownSchema_DeadLettersWithVendorAndVersionInDetail()
    {
        _registry.Setup(r => r.GetAsync("PVDAQ", "v1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((VendorSchemaMapping?)null);

        await BuildFunction().RunAsync(BuildMessage(ValidEnvelope), _actions.Object, CancellationToken.None);

        AssertDeadLetteredOnly("UnknownSchema");
        var detail = Json(_deadLetters[0].Detail);
        detail.GetProperty("error_type").GetString().Should().Be("UnknownSchema");
        detail.GetProperty("dataset_id").GetString().Should().Be("9068_ac_power");
        detail.GetProperty("vendor_id").GetString().Should().Be("PVDAQ");
        detail.GetProperty("schema_version").GetString().Should().Be("v1");
        _reader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SourceFile404_DeadLettersWithStoragePathInDetail()
    {
        _reader.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(404, "BlobNotFound"));

        await BuildFunction().RunAsync(BuildMessage(ValidEnvelope), _actions.Object, CancellationToken.None);

        AssertDeadLetteredOnly("SourceFileNotFound");
        var detail = Json(_deadLetters[0].Detail);
        detail.GetProperty("error_type").GetString().Should().Be("SourceFileNotFound");
        detail.GetProperty("dataset_id").GetString().Should().Be("9068_ac_power");
        detail.GetProperty("storage_path").GetString().Should().Be(StoragePath);
    }

    // ---- data-level defects: quarantine the file, leave the dead-letter queue empty, complete ----

    [Fact]
    public async Task EmptyFile_QuarantinesAndCompletes()
    {
        SetSource([]);

        await BuildFunction().RunAsync(BuildMessage(ValidEnvelope), _actions.Object, CancellationToken.None);

        AssertQuarantinedAndCompleted("EMPTY_DATASET");
    }

    [Fact]
    public async Task HeaderOnlyFile_QuarantinesAndCompletes()
    {
        SetSource(Encoding.UTF8.GetBytes("ts,sid,pwr_kw\n"));

        await BuildFunction().RunAsync(BuildMessage(ValidEnvelope), _actions.Object, CancellationToken.None);

        AssertQuarantinedAndCompleted("EMPTY_DATASET");
    }

    [Fact]
    public async Task Utf16File_QuarantinesAndCompletes()
    {
        var bytes = Encoding.Unicode.GetPreamble()
            .Concat(Encoding.Unicode.GetBytes("ts,sid,pwr_kw\n2026-03-15T10:00:00Z,site-1,10.0\n"))
            .ToArray();
        SetSource(bytes);

        await BuildFunction().RunAsync(BuildMessage(ValidEnvelope), _actions.Object, CancellationToken.None);

        AssertQuarantinedAndCompleted("UNSUPPORTED_ENCODING");
    }

    [Fact]
    public async Task UnparseableCsv_QuarantinesAndCompletes()
    {
        SetSource(Encoding.UTF8.GetBytes("ts,sid,pwr_kw\n2026-03-15T10:00:00Z,\"site-1,10.0\n"));

        await BuildFunction().RunAsync(BuildMessage(ValidEnvelope), _actions.Object, CancellationToken.None);

        AssertQuarantinedAndCompleted("UNPARSEABLE_CSV");
    }

    // ---- everything else: neither completed nor dead-lettered, so Service Bus redelivers ----

    [Fact]
    public async Task UnrecognisedException_IsRethrown_NeitherCompletedNorDeadLettered()
    {
        _mediator.Setup(m => m.Send(It.IsAny<ProcessDatasetCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        var act = () => BuildFunction(realHandler: false)
            .RunAsync(BuildMessage(ValidEnvelope), _actions.Object, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _deadLetters.Should().BeEmpty();
        _actions.Verify(a => a.CompleteMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<CancellationToken>()), Times.Never);
        _quarantine.VerifyNoOtherCalls();
    }

    [Theory]
    [MemberData(nameof(FileLevelExceptions))]
    public async Task FileLevelException_NoLongerEscapesTheHandler_SoTheFunctionDoesNotDeadLetterIt(Exception escaped)
    {
        // The handler quarantines these (T030); the function has no catch for them (T031), so one that
        // somehow reached it is unrecognised and rethrown for redelivery rather than dead-lettered.
        _mediator.Setup(m => m.Send(It.IsAny<ProcessDatasetCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(escaped);

        var act = () => BuildFunction(realHandler: false)
            .RunAsync(BuildMessage(ValidEnvelope), _actions.Object, CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
        _deadLetters.Should().BeEmpty();
        _actions.Verify(a => a.CompleteMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    public static TheoryData<Exception> FileLevelExceptions() =>
        new()
        {
            new EmptyDatasetException(),
            new UnsupportedEncodingException("UTF-16 LE"),
        };
}
