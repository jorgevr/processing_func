using System.Text;
using Azure.Messaging.ServiceBus;
using DatasetProcessingFunction.Application.Commands;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Domain.ValueObjects;
using DatasetProcessingFunction.Functions;
using DatasetProcessingFunction.Infrastructure.Contracts;
using FluentAssertions;
using MediatR;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DatasetProcessingFunction.IntegrationTests.Functions;

/// <summary>
/// T073 (R3.10): the identical CloudEvent delivered twice produces one silver write and one publish; the
/// second message completes, and is neither dead-lettered nor abandoned. Real function and handler.
/// </summary>
public sealed class IdempotentConsumeTests
{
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

    private const string Csv = "ts,sid,pwr_kw\n2026-03-15T10:00:00Z,s,1\n2026-03-15T10:01:00Z,s,2\n";

    private readonly Mock<IDatasetReader> _reader = new();
    private readonly Mock<ISilverWriter> _silver = new();
    private readonly Mock<IQuarantineWriter> _quarantine = new();
    private readonly Mock<ISchemaRegistry> _registry = new();
    private readonly Mock<ServiceBusMessageActions> _actions = new();
    private readonly CapturingValidatedPublisher _publisher = new();
    private readonly InMemoryProcessingStateStore _state = new();

    public IdempotentConsumeTests()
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
            .ReturnsAsync(new SilverWriteResult(new Uri("https://x/silver/9068_ac_power/"), [new DateOnly(2026, 3, 15)], 2));
    }

    private ProcessDatasetFunction BuildFunction()
    {
        var handler = new ProcessDatasetCommandHandler(
            _reader.Object, _silver.Object, _quarantine.Object, _registry.Object, _publisher,
            new CsvParserService(), new SchemaTransformer(), new DataQualityValidator(), new RecordEnricher(),
            Mock.Of<IProcessingMetricsEmitter>(), TestQuality.Writer(), new QualityAssessor(), _state,
            NullLogger<ProcessDatasetCommandHandler>.Instance);
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<ProcessDatasetCommand>(), It.IsAny<CancellationToken>()))
            .Returns((ProcessDatasetCommand c, CancellationToken t) => handler.Handle(c, t));
        return new ProcessDatasetFunction(
            mediator.Object, new DatasetAvailableEventValidator(),
            Mock.Of<DatasetProcessingFunction.Application.Interfaces.ISourceBusyRescheduler>(),
            Microsoft.Extensions.Options.Options.Create(new DatasetProcessingFunction.Infrastructure.Configuration.ProcessingStateSettings()), NullLogger<ProcessDatasetFunction>.Instance);
    }

    private static ServiceBusReceivedMessage Message(int deliveryCount) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: new BinaryData(Encoding.UTF8.GetBytes(Envelope)),
            messageId: Guid.NewGuid().ToString(),
            deliveryCount: deliveryCount);

    [Fact]
    public async Task DuplicateDelivery_OfTheIdenticalCloudEvent_WritesOnce_PublishesOnce_AndCompletesBoth()
    {
        var function = BuildFunction();

        await function.RunAsync(Message(1), _actions.Object, CancellationToken.None);
        await function.RunAsync(Message(1), _actions.Object, CancellationToken.None);

        _silver.Verify(w => w.WriteAsync(
            It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(),
            It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()), Times.Once);
        _publisher.Published.Should().ContainSingle();
        _actions.Verify(a => a.CompleteMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _actions.Verify(a => a.DeadLetterMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<Dictionary<string, object>>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _actions.Verify(a => a.AbandonMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()), Times.Never);
        _state.MarkerCount.Should().Be(1);
    }
}
