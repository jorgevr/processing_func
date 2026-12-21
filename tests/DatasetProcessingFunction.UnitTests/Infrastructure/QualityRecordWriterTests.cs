using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Domain.ValueObjects;
using DatasetProcessingFunction.Infrastructure.Contracts;
using DatasetProcessingFunction.Infrastructure.Storage;
using DatasetProcessingFunction.UnitTests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Polly;
using Polly.Registry;

namespace DatasetProcessingFunction.UnitTests.Infrastructure;

/// <summary>T056 / T091: quality record writer (R3.9, brief FR-11, FR-13).</summary>
public sealed class QualityRecordWriterTests
{
    private const string Container = "silver";
    private const string ContainerUri = "http://127.0.0.1:10000/devstoreaccount1/silver";
    private static readonly Guid Correlation = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid EventId = Guid.Parse("3f2a7c58-9b1e-4d0a-8f6c-2e5b1a7d9c04");
    private static readonly DateTimeOffset Start = new(2026, 3, 15, 0, 0, 0, TimeSpan.Zero);

    private static SourceIdentity Source(string url = "https://oedi.example/9068/ac_power.csv") =>
        new(9068, "ac_power", url, "PVDAQ");

    private static VendorSchemaMapping Mapping() => new()
    {
        VendorId = "PVDAQ",
        SchemaVersion = "v1",
        ColumnMappings =
        [
            new ColumnMapping("measured_on", "timestamp", "datetime", null),
            new ColumnMapping("power", "power_w", "decimal", null),
            new ColumnMapping("temp", "temp_c", "decimal", null),
        ],
        RequiredFields = ["measured_on"],
    };

    private static QualityAssessment Assessment(
        SourceIdentity? source = null, int version = 1, DateTimeOffset? processedAt = null,
        int rows = 6, IReadOnlyDictionary<string, int>? blanks = null)
    {
        var records = Enumerable.Range(0, rows).Select(i =>
        {
            var ts = Start.AddMinutes(i * 5);
            return new CanonicalRecord("9068", ts, ts, "9068_ac_power", "v1",
                new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                { ["timestamp"] = ts, ["power_w"] = 1m, ["temp_c"] = 2m });
        }).ToList();
        var accepted = records.Select((r, i) => new RawRecord(i + 1, new Dictionary<string, string>
        { ["measured_on"] = r.Timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") })).ToList();
        var rejected = new List<RejectedRow>
        {
            new(new RawRecord(rows + 1, new Dictionary<string, string>()), new RowRejection(rows, "TYPE_MISMATCH")),
        };
        var validation = new ValidationResult(rows + 1, accepted, rejected);
        var run = new QualityRunInfo(source ?? Source(), version, Correlation, EventId,
            processedAt ?? new DateTimeOffset(2026, 3, 16, 8, 0, 0, TimeSpan.Zero), "v1");
        return new QualityAssessor().Assess(run, Mapping(), validation,
            new DataDatePartitioner().Partition(records.Select((r, i) => (i + 1, r)).ToList()),
            blanks ?? new Dictionary<string, int>());
    }

    private static (QualityRecordWriter Writer, InMemoryBlobContainer Store) NewWriter()
    {
        var store = new InMemoryBlobContainer();
        var containerMock = new Mock<BlobContainerClient>();
        containerMock.SetupGet(c => c.Uri).Returns(new Uri(ContainerUri));
        containerMock.Setup(c => c.GetBlobClient(It.IsAny<string>())).Returns((string name) =>
        {
            var blob = new Mock<BlobClient>();
            blob.SetupGet(b => b.Uri).Returns(new Uri($"{ContainerUri}/{name}"));
            blob.Setup(b => b.UploadAsync(It.IsAny<Stream>(), true, It.IsAny<CancellationToken>()))
                .Returns((Stream s, bool _, CancellationToken _) =>
                {
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    store.Put(name, ms.ToArray());
                    return Task.FromResult(Response.FromValue(
                        BlobsModelFactory.BlobContentInfo(new ETag("e"), DateTimeOffset.UtcNow, [], "v1", 0L),
                        Mock.Of<Response>()));
                });
            return blob.Object;
        });
        var service = new Mock<BlobServiceClient>();
        service.Setup(s => s.GetBlobContainerClient(Container)).Returns(containerMock.Object);

        var provider = new Mock<ResiliencePipelineProvider<string>>();
        provider.Setup(p => p.GetPipeline("quality-write")).Returns(ResiliencePipeline.Empty);

        var validator = VendoredContractValidator.FromEmbeddedResource(
            typeof(VendoredContractValidator).Assembly, QualityRecordWriter.EmbeddedResourceName,
            QualityRecordWriter.ExpectedSchemaId);
        return (new QualityRecordWriter(service.Object, Container, validator, provider.Object,
            NullLogger<QualityRecordWriter>.Instance), store);
    }

    private static string Path(SourceIdentity s, int v) => $"_quality/{s.DatasetId}/{s.SourceObjectId}/v{v}.json";

    [Fact]
    public async Task WritesOneRecord_AtTheQualityPath_AndReturnsItsUri()
    {
        var (writer, store) = NewWriter();
        var src = Source();

        var prepared = writer.Prepare(Assessment(src, version: 3));
        var uri = await writer.WriteAsync(prepared);

        store.List().Should().Equal(Path(src, 3));
        uri.Should().Be(new Uri($"{ContainerUri}/{Path(src, 3)}"));
        prepared.Uri.Should().Be(uri); // known in Prepare, so the event can point at it (US6)
    }

    [Fact]
    public async Task Record_CarriesIdentityCountsRangeSeriesAndTimezone()
    {
        var (writer, store) = NewWriter();
        var src = Source();

        await writer.WriteAsync(writer.Prepare(Assessment(src, rows: 6)));

        using var doc = JsonDocument.Parse(store.GetText(Path(src, 1))!);
        var r = doc.RootElement;
        r.GetProperty("dataset_id").GetString().Should().Be("9068_ac_power");
        r.GetProperty("source_object_id").GetString().Should().Be(src.SourceObjectId);
        r.GetProperty("version").GetInt32().Should().Be(1);
        r.GetProperty("correlation_id").GetString().Should().Be(Correlation.ToString("D"));
        r.GetProperty("event_id").GetString().Should().Be(EventId.ToString("D"));
        r.GetProperty("source_vendor").GetString().Should().Be("PVDAQ");
        r.GetProperty("source_class").GetString().Should().Be("historical-static");
        r.GetProperty("outcome").GetString().Should().Be("silver");
        r.TryGetProperty("file_reason_code", out _).Should().BeFalse();
        r.GetProperty("processed_at").GetString().Should().StartWith("2026-03-16T08:00:00");
        r.GetProperty("source_timezone_assumption").GetString().Should().Be("explicit_offset");
        var counts = r.GetProperty("counts");
        counts.GetProperty("source").GetInt32().Should().Be(7);
        counts.GetProperty("silver").GetInt32().Should().Be(6);
        counts.GetProperty("quarantine").GetInt32().Should().Be(1);
        counts.GetProperty("identical_duplicates").GetInt32().Should().Be(0);
        r.GetProperty("quarantine_by_reason").GetProperty("TYPE_MISMATCH").GetInt32().Should().Be(1);
        r.GetProperty("observed_range").GetProperty("start").GetString().Should().StartWith("2026-03-15T00:00:00");
        r.GetProperty("observed_range").GetProperty("end").GetString().Should().StartWith("2026-03-15T00:25:00");
        r.GetProperty("partitions").EnumerateArray().Select(e => e.GetString()).Should().Equal("2026-03-15");

        var power = r.GetProperty("series").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "power_w");
        power.GetProperty("frequency_source").GetString().Should().Be("inferred");
        power.GetProperty("expected_frequency_minutes").GetInt32().Should().Be(5);
        power.GetProperty("inferred_frequency_minutes").GetInt32().Should().Be(5);
        power.GetProperty("frequency_mismatch").GetBoolean().Should().BeFalse();
        power.GetProperty("timestamps_present").GetInt32().Should().Be(6);
        power.GetProperty("timestamps_expected").GetInt32().Should().Be(6);
        power.GetProperty("completeness_ratio").GetDouble().Should().Be(1.0);
        power.GetProperty("mapping_version").GetString().Should().Be("v1");
        power.GetProperty("blank_cells_as_null").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task BlankCellsAsNull_AreWritten_PerSeries_AndValidate()
    {
        var (writer, store) = NewWriter();
        var src = Source();
        var blanks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["power_w"] = 4, ["temp_c"] = 0 };

        var prepared = writer.Prepare(Assessment(src, blanks: blanks)); // Prepare validates against the schema
        await writer.WriteAsync(prepared);

        using var doc = JsonDocument.Parse(store.GetText(Path(src, 1))!);
        var series = doc.RootElement.GetProperty("series").EnumerateArray()
            .ToDictionary(s => s.GetProperty("name").GetString()!, s => s.GetProperty("blank_cells_as_null").GetInt32());
        series.Should().BeEquivalentTo(new Dictionary<string, int> { ["power_w"] = 4, ["temp_c"] = 0 });
    }

    [Fact]
    public async Task Undetermined_SeriesWriteNullFrequencyAndCompleteness()
    {
        var (writer, store) = NewWriter();
        var src = Source();

        await writer.WriteAsync(writer.Prepare(Assessment(src, rows: 2)));

        using var doc = JsonDocument.Parse(store.GetText(Path(src, 1))!);
        var s = doc.RootElement.GetProperty("series").EnumerateArray().First();
        s.GetProperty("frequency_source").GetString().Should().Be("undetermined");
        s.GetProperty("expected_frequency_minutes").ValueKind.Should().Be(JsonValueKind.Null);
        s.GetProperty("completeness_ratio").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Rerun_ReplacesTheSingleRecord_DifferingOnlyInProcessedAt()
    {
        var (writer, store) = NewWriter();
        var src = Source();

        await writer.WriteAsync(writer.Prepare(Assessment(src, processedAt: new DateTimeOffset(2026, 3, 16, 8, 0, 0, TimeSpan.Zero))));
        var first = store.GetText(Path(src, 1))!;
        await writer.WriteAsync(writer.Prepare(Assessment(src, processedAt: new DateTimeOffset(2026, 3, 17, 9, 30, 0, TimeSpan.Zero))));
        var second = store.GetText(Path(src, 1))!;

        store.List().Should().ContainSingle();
        second.Should().NotBe(first);
        StripProcessedAt(second).Should().Be(StripProcessedAt(first));
    }

    [Fact]
    public async Task TwoSources_DoNotOverwriteEachOther()
    {
        var (writer, store) = NewWriter();
        var a = Source("https://oedi.example/9068/ac_power.csv");
        var b = Source("https://oedi.example/9068/dc_power.csv");

        await writer.WriteAsync(writer.Prepare(Assessment(a)));
        await writer.WriteAsync(writer.Prepare(Assessment(b)));

        store.List().Should().BeEquivalentTo([Path(a, 1), Path(b, 1)]);
    }

    [Fact]
    public async Task DifferentVersions_AreDifferentRecords()
    {
        var (writer, store) = NewWriter();
        var src = Source();

        await writer.WriteAsync(writer.Prepare(Assessment(src, version: 1)));
        await writer.WriteAsync(writer.Prepare(Assessment(src, version: 2)));

        store.List().Should().BeEquivalentTo([Path(src, 1), Path(src, 2)]);
    }

    [Fact]
    public async Task FileLevelOutcome_WritesFileReasonCode_EmptySeries_ZeroSilver()
    {
        var (writer, store) = NewWriter();
        var src = Source();
        var run = new QualityRunInfo(src, 1, Correlation, EventId, DateTimeOffset.UtcNow, "unknown");
        var assessment = new QualityAssessor().AssessFile(run, "UNSUPPORTED_ENCODING", sourceRows: null);

        await writer.WriteAsync(writer.Prepare(assessment));

        using var doc = JsonDocument.Parse(store.GetText(Path(src, 1))!);
        var r = doc.RootElement;
        r.GetProperty("outcome").GetString().Should().Be("quarantined_file");
        r.GetProperty("file_reason_code").GetString().Should().Be("UNSUPPORTED_ENCODING");
        r.GetProperty("counts").GetProperty("silver").GetInt32().Should().Be(0);
        r.GetProperty("series").GetArrayLength().Should().Be(0);
        r.GetProperty("partitions").GetArrayLength().Should().Be(0);
        r.GetProperty("source_timezone_assumption").GetString().Should().Be("not_applicable");
        r.TryGetProperty("observed_range", out var range).Should().BeFalse(range.ToString());
    }

    [Fact]
    public async Task Prepare_RejectsARecordThatFailsTheSchema_AndNothingIsWritten()
    {
        var (writer, store) = NewWriter();
        var bad = Assessment() with { SourceClass = "not-a-class" };

        var act = () => writer.Prepare(bad);

        var ex = act.Should().Throw<QualityRecordInvalidException>().Which;
        ex.Reason.Should().Be("QualityRecordInvalid");
        ex.Errors.Should().NotBeEmpty();
        store.IsEmpty.Should().BeTrue();
        await Task.CompletedTask;
    }

    [Fact]
    public void Prepare_RejectsAMappingVersionOutsideTheContractPattern()
    {
        var (writer, _) = NewWriter();
        var a = Assessment();
        var bad = a with { Series = a.Series.Select(s => s with { MappingVersion = "1.0" }).ToList() };

        var act = () => writer.Prepare(bad);

        act.Should().Throw<QualityRecordInvalidException>();
    }

    private static string StripProcessedAt(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return string.Join("\n", doc.RootElement.EnumerateObject()
            .Where(p => p.Name != "processed_at").Select(p => $"{p.Name}={p.Value.GetRawText()}"));
    }
}
