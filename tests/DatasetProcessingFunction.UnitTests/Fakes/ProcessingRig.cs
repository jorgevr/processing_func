using System.Text;
using DatasetProcessingFunction.Application.Commands;
using DatasetProcessingFunction.Application.Events;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Infrastructure.Contracts;
using DatasetProcessingFunction.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DatasetProcessingFunction.UnitTests.Fakes;

/// <summary>
/// The real handler with the real silver, quarantine, quality and state adapters over in-memory blob
/// containers that honour ETags; only the source reader, schema registry and publisher are fakes.
/// Hooks let a test pause a handler at the reader or at the publish step to interleave another one.
/// </summary>
internal sealed class ProcessingRig
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 15, 10, 0, 0, TimeSpan.Zero);

    public const string Header = "ts,sid,pwr_kw\n";

    public StateBlobFake Blobs { get; } = new();
    public MutableTimeProvider Clock { get; } = new(T0);
    public List<DatasetValidatedEvent> Published { get; } = [];
    public Dictionary<Uri, string> Files { get; } = [];
    public Func<Uri, Task>? OnRead { get; set; }
    public Func<DatasetValidatedEvent, Task>? OnPublish { get; set; }
    public bool FailPublish { get; set; }
    public int Reads;
    public BlobProcessingStateStore State { get; }
    public ProcessDatasetCommandHandler Handler { get; }

    public ProcessingRig(IProcessingMetricsEmitter? emitter = null)
    {
        var pipelines = StateBlobFake.Pipelines();
        State = new BlobProcessingStateStore(
            Blobs.Service, StateBlobFake.ContainerName, TimeSpan.FromSeconds(300), Clock, pipelines,
            NullLogger<BlobProcessingStateStore>.Instance);

        var reader = new Mock<IDatasetReader>();
        reader.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .Returns(async (Uri uri, CancellationToken _) =>
            {
                Interlocked.Increment(ref Reads);
                if (OnRead is { } hook) await hook(uri);
                return (Stream)new MemoryStream(Encoding.UTF8.GetBytes(Files[uri]));
            });

        var registry = new Mock<ISchemaRegistry>();
        registry.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>())).ReturnsAsync(Mapping());

        var publisher = new Mock<IDatasetValidatedPublisher>();
        publisher.Setup(p => p.Prepare(It.IsAny<DatasetValidatedEvent>()))
            .Returns((DatasetValidatedEvent e) => new PreparedDatasetValidatedEvent(e, "{}"));
        publisher.Setup(p => p.PublishAsync(It.IsAny<PreparedDatasetValidatedEvent>(), It.IsAny<CancellationToken>()))
            .Returns(async (PreparedDatasetValidatedEvent e, CancellationToken _) =>
            {
                if (OnPublish is { } hook) await hook(e.Event);
                if (FailPublish) throw new IOException("publish failed");
                lock (Published) Published.Add(e.Event);
            });

        var quarantineContract = VendoredContractValidator.FromEmbeddedResource(
            typeof(VendoredContractValidator).Assembly, QuarantineWriter.EmbeddedResourceName);
        var qualityContract = VendoredContractValidator.FromEmbeddedResource(
            typeof(VendoredContractValidator).Assembly, QualityRecordWriter.EmbeddedResourceName,
            QualityRecordWriter.ExpectedSchemaId);

        Handler = new ProcessDatasetCommandHandler(
            reader.Object,
            new SilverWriter(Blobs.Service, StateBlobFake.ContainerName, NullLogger<SilverWriter>.Instance),
            new QuarantineWriter(Blobs.Service, StateBlobFake.QuarantineContainerName, quarantineContract, pipelines,
                NullLogger<QuarantineWriter>.Instance),
            registry.Object, publisher.Object, new CsvParserService(), new SchemaTransformer(),
            new DataQualityValidator(), new RecordEnricher(), emitter ?? Mock.Of<IProcessingMetricsEmitter>(),
            new QualityRecordWriter(Blobs.Service, StateBlobFake.ContainerName, qualityContract, pipelines,
                NullLogger<QualityRecordWriter>.Instance),
            new QualityAssessor(), State, NullLogger<ProcessDatasetCommandHandler>.Instance, Clock);
    }

    public static VendorSchemaMapping Mapping() => new()
    {
        VendorId = "vendor-abc",
        SchemaVersion = "v2",
        Delimiter = ',',
        Encoding = "UTF-8",
        ColumnMappings =
        [
            new ColumnMapping("ts", "timestamp", "datetime", null),
            new ColumnMapping("sid", "site_id", "string", null),
            new ColumnMapping("pwr_kw", "power_w", "decimal", "kw_to_w"),
        ],
        RequiredFields = ["ts", "sid"],
    };

    /// <summary>
    /// Registers a source file for <paramref name="version"/> and returns its command. Rows are given as
    /// (date, power) pairs; a power of <c>abc</c> is a row that is quarantined.
    /// </summary>
    public ProcessDatasetCommand Add(long version, string fileHash, params (string Date, string Power)[] rows)
    {
        var uri = new Uri($"http://127.0.0.1:10000/devstoreaccount1/bronze/9068_ac_power_v{version}_{fileHash}.csv");
        var csv = new StringBuilder(Header);
        var minute = 0;
        foreach (var (date, power) in rows)
            csv.Append($"{date}T10:{minute++:D2}:00Z,site-1,{power}\n");
        Files[uri] = csv.ToString();

        return TestCommands.Create("9068_ac_power", uri, "vendor-abc", "v2", "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99") with
        {
            EventId = Guid.NewGuid().ToString("D"),
            Version = version,
            FileHash = fileHash,
            // not the trace id the activity-listener tests look for: these suites run in parallel with them
            TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        };
    }

    public static IEnumerable<string> SilverPartitions(InMemoryBlobContainer silver) =>
        silver.List("9068_ac_power/").Where(n => n.EndsWith(".parquet", StringComparison.Ordinal));
}
