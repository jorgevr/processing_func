using System.Text;
using DatasetProcessingFunction.Application.Commands;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DatasetProcessingFunction.IntegrationTests;

/// <summary>
/// End-to-end integration tests. These require Docker (Azurite + Service Bus emulator) running.
/// Run with: dotnet test tests/DatasetProcessingFunction.IntegrationTests/
/// </summary>
public sealed class ProcessDatasetEndToEndTests
{
    private static readonly string FixturesDir =
        Path.Combine(AppContext.BaseDirectory, "fixtures");

    private static VendorSchemaMapping BuildMapping() => new()
    {
        VendorId = "vendor-abc",
        SchemaVersion = "v2",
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

    private static ProcessDatasetCommandHandler BuildHandler(
        Mock<IDatasetReader> readerMock,
        Mock<ISilverWriter> writerMock,
        Mock<ISchemaRegistry> registryMock,
        CapturingValidatedPublisher publisher,
        Mock<IQuarantineWriter>? quarantineMock = null)
    {
        var metricsEmitterMock = new Mock<IProcessingMetricsEmitter>();
        return new ProcessDatasetCommandHandler(
            readerMock.Object, writerMock.Object, (quarantineMock ?? new Mock<IQuarantineWriter>()).Object, registryMock.Object,
            publisher, new CsvParserService(), new SchemaTransformer(),
            new DataQualityValidator(), new RecordEnricher(), metricsEmitterMock.Object,
            TestQuality.Writer(), new QualityAssessor(), new InMemoryProcessingStateStore(), NullLogger<ProcessDatasetCommandHandler>.Instance);
    }

    [Fact]
    public async Task ValidDataset_ProcessesSuccessfully_WritesToSilver()
    {
        var csvBytes = await File.ReadAllBytesAsync(Path.Combine(FixturesDir, "vendor-abc-v2-valid.csv"));

        var readerMock = new Mock<IDatasetReader>();
        readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));

        var writerMock = new Mock<ISilverWriter>();
        writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SilverWriteResult(new Uri("https://onelake.dfs.fabric.microsoft.com/bronze/test.parquet"), [], 0));

        var registryMock = new Mock<ISchemaRegistry>();
        registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());

        var publisher = new CapturingValidatedPublisher();

        var handler = BuildHandler(readerMock, writerMock, registryMock, publisher);

        var result = await handler.Handle(
            TestCommands.Create(
                "vendor-abc-20260315-001",
                new Uri("abfss://raw@store.dfs.core.windows.net/datasets/vendor-abc/20260315/data.csv"),
                "vendor-abc", "v2",
                "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"),
            CancellationToken.None);

        result.Should().BeOfType<ProcessDatasetResult.Published>().Which.RecordCount.Should().Be(5);
        // T069 (R3.9, R3.8): one event per successful run, correlated to the inbound event.
        var evt = publisher.Published.Should().ContainSingle().Subject;
        evt.RecordCount.Should().Be(5);
        evt.CorrelationId.Should().Be("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        evt.QualityRef.Should().Be(TestQuality.RecordUri);
        evt.SilverPath.AbsoluteUri.Should().EndWith("/silver/9068_ac_power/");
        writerMock.Verify(w => w.WriteAsync(
            It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MissingTimestampRow_IsQuarantined_TheRestReachSilver()
    {
        var csvBytes = await File.ReadAllBytesAsync(
            Path.Combine(FixturesDir, "vendor-abc-v2-missing-timestamp.csv"));

        var readerMock = new Mock<IDatasetReader>();
        readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));

        var writerMock = new Mock<ISilverWriter>();
        writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SilverWriteResult(new Uri("https://store.blob.core.windows.net/silver/x/"), [], 0));
        var quarantineMock = new Mock<IQuarantineWriter>();
        var captured = new List<RowQuarantineRequest>();
        quarantineMock.Setup(q => q.PrepareRows(It.IsAny<RowQuarantineRequest>()))
            .Returns((RowQuarantineRequest r) =>
            {
                captured.Add(r);
                return new PreparedQuarantine(r.Source, r.Version, QuarantineScope.Row, "{}", new byte[] { 1 });
            });
        quarantineMock.Setup(q => q.WriteRowsAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QuarantineWriteResult(new Uri("https://store.blob.core.windows.net/quarantine/x/reason.json")));
        var registryMock = new Mock<ISchemaRegistry>();
        registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());

        var publisher = new CapturingValidatedPublisher();
        var handler = BuildHandler(readerMock, writerMock, registryMock, publisher, quarantineMock);

        var result = await handler.Handle(
            TestCommands.Create(
                "vendor-abc-20260315-002",
                new Uri("abfss://raw@store.dfs.core.windows.net/datasets/vendor-abc/20260315/bad.csv"),
                "vendor-abc", "v2",
                "00-abc123-xyz456-01"),
            CancellationToken.None);

        // Row-level rejection (R3.4): the one bad row is quarantined, the other two reach silver.
        result.Should().BeOfType<ProcessDatasetResult.Published>().Which.RecordCount.Should().Be(2);
        var rejected = captured.Should().ContainSingle().Which.Rejected.Should().ContainSingle().Subject;
        rejected.Why.Rule.Should().Be("RequiredField");
        rejected.Why.Field.Should().Be("ts");
        rejected.Why.RowIndex.Should().Be(0);
        writerMock.Verify(w => w.WriteAsync(
            It.IsAny<SourceIdentity>(), It.Is<IReadOnlyList<DataDatePartition>>(p => p.Sum(x => x.Records.Count) == 2),
            It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()), Times.Once);
        quarantineMock.Verify(q => q.WriteRowsAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NonNumericRow_IsQuarantined_TheRestReachSilver()
    {
        var csvBytes = await File.ReadAllBytesAsync(
            Path.Combine(FixturesDir, "vendor-abc-v2-invalid-range.csv"));

        var readerMock = new Mock<IDatasetReader>();
        readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));

        var writerMock = new Mock<ISilverWriter>();
        writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SilverWriteResult(new Uri("https://store.blob.core.windows.net/silver/x/"), [], 0));
        var quarantineMock = new Mock<IQuarantineWriter>();
        var captured = new List<RowQuarantineRequest>();
        quarantineMock.Setup(q => q.PrepareRows(It.IsAny<RowQuarantineRequest>()))
            .Returns((RowQuarantineRequest r) =>
            {
                captured.Add(r);
                return new PreparedQuarantine(r.Source, r.Version, QuarantineScope.Row, "{}", new byte[] { 1 });
            });
        quarantineMock.Setup(q => q.WriteRowsAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QuarantineWriteResult(new Uri("https://store.blob.core.windows.net/quarantine/x/reason.json")));
        var registryMock = new Mock<ISchemaRegistry>();
        registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());

        var publisher = new CapturingValidatedPublisher();
        var handler = BuildHandler(readerMock, writerMock, registryMock, publisher, quarantineMock);

        var result = await handler.Handle(
            TestCommands.Create(
                "vendor-abc-20260315-003",
                new Uri("abfss://raw@store.dfs.core.windows.net/datasets/vendor-abc/20260315/bad-range.csv"),
                "vendor-abc", "v2",
                "00-abc123-xyz456-01"),
            CancellationToken.None);

        // Row-level rejection (R3.4): the one bad row is quarantined, the other two reach silver.
        result.Should().BeOfType<ProcessDatasetResult.Published>().Which.RecordCount.Should().Be(2);
        var rejected = captured.Should().ContainSingle().Which.Rejected.Should().ContainSingle().Subject;
        rejected.Why.Rule.Should().Be("NumericParse");
        rejected.Why.Field.Should().Be("pwr_kw");
        rejected.Why.RowIndex.Should().Be(0);
        writerMock.Verify(w => w.WriteAsync(
            It.IsAny<SourceIdentity>(), It.Is<IReadOnlyList<DataDatePartition>>(p => p.Sum(x => x.Records.Count) == 2),
            It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()), Times.Once);
        quarantineMock.Verify(q => q.WriteRowsAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EmptyDataset_IsQuarantinedAsFile_NoSilverWrite()
    {
        var csvBytes = await File.ReadAllBytesAsync(
            Path.Combine(FixturesDir, "vendor-abc-v2-empty.csv"));

        var readerMock = new Mock<IDatasetReader>();
        readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));

        var writerMock = new Mock<ISilverWriter>();
        var registryMock = new Mock<ISchemaRegistry>();
        registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());

        var publisher = new CapturingValidatedPublisher();
        var handler = BuildHandler(readerMock, writerMock, registryMock, publisher);

        var result = await handler.Handle(
            TestCommands.Create(
                "vendor-abc-20260315-004",
                new Uri("abfss://raw@store.dfs.core.windows.net/datasets/vendor-abc/20260315/empty.csv"),
                "vendor-abc", "v2",
                "00-abc123-empty-01"),
            CancellationToken.None);

        result.Should().Be(new ProcessDatasetResult.QuarantinedFile("EMPTY_DATASET", TestQuality.RecordUri));

        writerMock.Verify(w => w.WriteAsync(
            It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
