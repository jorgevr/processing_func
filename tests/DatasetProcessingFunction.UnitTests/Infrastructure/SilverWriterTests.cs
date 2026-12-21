using Azure;
using DatasetProcessingFunction.Application.Interfaces;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.UnitTests.Fakes;
using DatasetProcessingFunction.Domain.ValueObjects;
using DatasetProcessingFunction.Infrastructure.Storage;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace DatasetProcessingFunction.UnitTests.Infrastructure;

public sealed class SilverWriterTests
{
    private static VendorSchemaMapping BuildMapping(params ColumnMapping[] extra) => new()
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
            ..extra
        ],
        RequiredFields = ["ts", "sid"]
    };

    private static CanonicalRecord MakeRecord(string siteId = "s1", decimal power = 10.5m) =>
        new(
            SiteId: siteId,
            Timestamp: DateTimeOffset.UtcNow,
            IngestionTime: DateTimeOffset.UtcNow,
            SourceDatasetId: "d1",
            SchemaVersion: "v2",
            Fields: new Dictionary<string, object> { ["power_w"] = power });

    [Fact]
    public void BuildSchema_AlwaysContainsFiveEnrichmentColumns()
    {
        var schema = SilverWriter.BuildSchema(BuildMapping());

        schema.DataFields.Should().Contain(f => f.Name == "site_id");
        schema.DataFields.Should().Contain(f => f.Name == "timestamp");
        schema.DataFields.Should().Contain(f => f.Name == "ingestion_time");
        schema.DataFields.Should().Contain(f => f.Name == "source_dataset_id");
        schema.DataFields.Should().Contain(f => f.Name == "schema_version");
    }

    [Fact]
    public void BuildSchema_DatetimeColumns_UseDateTimeDataField()
    {
        var schema = SilverWriter.BuildSchema(BuildMapping());

        schema.Fields.OfType<DateTimeDataField>().Select(f => f.Name)
            .Should().Contain("timestamp")
            .And.Contain("ingestion_time");
    }

    [Fact]
    public void BuildSchema_DecimalColumns_UseDecimalDataField()
    {
        var schema = SilverWriter.BuildSchema(BuildMapping());

        var decField = schema.Fields.OfType<DecimalDataField>()
            .Should().ContainSingle(f => f.Name == "power_w").Subject;
        decField.Precision.Should().Be(18);
        decField.Scale.Should().Be(6);
    }

    [Fact]
    public void BuildSchema_VendorColumnDuplicatingEnrichmentName_IsSkipped()
    {
        // "site_id" is an enrichment column — vendor re-mapping it should NOT produce a duplicate
        var mapping = BuildMapping(new ColumnMapping("raw_sid", "site_id", "string", null));

        var schema = SilverWriter.BuildSchema(mapping);

        schema.DataFields.Count(f => f.Name == "site_id").Should().Be(1);
    }

    [Fact]
    public void BuildSchema_TotalColumnCount_IsEnrichmentPlusNonDuplicateVendorColumns()
    {
        // mapping: ts→timestamp (enrichment dup, skipped), sid→site_id (enrichment dup, skipped), pwr_kw→power_w (kept)
        // enrichment: 5 fixed columns
        // non-duplicate vendor: power_w = 1
        // total = 6
        var schema = SilverWriter.BuildSchema(BuildMapping());

        schema.DataFields.Length.Should().Be(6);
    }

    [Fact]
    public void BuildColumnArray_DecimalType_ReturnsNullableDecimalArray()
    {
        var records = new List<CanonicalRecord>
        {
            new("s1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "d1", "v2",
                new Dictionary<string, object> { ["power_w"] = 10.5m }),
            new("s2", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "d1", "v2",
                new Dictionary<string, object>())
        };

        var result = SilverWriter.BuildColumnArray(records, "power_w", "decimal");

        result.Should().BeOfType<decimal?[]>();
        var arr = (decimal?[])result;
        arr[0].Should().Be(10.5m);
        arr[1].Should().BeNull();
    }

    [Theory]
    [InlineData("decimal", typeof(decimal?[]))]
    [InlineData("double", typeof(double?[]))]
    [InlineData("float", typeof(float?[]))]
    [InlineData("int", typeof(int?[]))]
    [InlineData("long", typeof(long?[]))]
    public void BuildColumnArray_BlankNumericCell_IsWrittenAsNull_NeverZero(string dataType, Type arrayType)
    {
        // A blank numeric cell reaches the writer as an absent field (T043, research D7).
        var records = new List<CanonicalRecord>
        {
            new("s1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "d1", "v2", new Dictionary<string, object>())
        };

        var result = SilverWriter.BuildColumnArray(records, "power_w", dataType);

        result.Should().BeAssignableTo(arrayType);
        result.GetValue(0).Should().BeNull();
    }

    [Fact]
    public void BuildSchema_PassThroughMode_ExtraColumnsAddedAsStringFields()
    {
        var mapping = BuildMapping();
        mapping.PassThroughUnmapped = true;
        var records = new List<CanonicalRecord>
        {
            new("s1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "d1", "v2",
                new Dictionary<string, object>
                {
                    ["power_w"] = 10.5m,
                    ["dc_current_string_01"] = "3.75"  // pass-through column
                })
        };

        var schema = SilverWriter.BuildSchema(mapping, records);

        schema.DataFields.Should().Contain(f => f.Name == "dc_current_string_01");
        var extraField = schema.DataFields.First(f => f.Name == "dc_current_string_01");
        extraField.ClrType.Should().Be(typeof(string));
    }

    [Fact]
    public void BuildSchema_PassThroughMode_NoExtraColumns_SchemaUnchanged()
    {
        var mapping = BuildMapping();
        mapping.PassThroughUnmapped = true;
        var records = new List<CanonicalRecord>
        {
            MakeRecord()  // Fields only contains power_w (a canonical name)
        };

        var schema = SilverWriter.BuildSchema(mapping, records);

        // power_w is in ColumnMappings → not a pass-through; total = 6 (same as non-pass-through)
        schema.DataFields.Length.Should().Be(6);
    }

    [Fact]
    public void BuildColumnArray_StringType_ReturnsNullableStringArray()
    {
        var records = new List<CanonicalRecord>
        {
            new("site-1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "d1", "v2",
                new Dictionary<string, object> { ["label"] = "hello" })
        };

        var result = SilverWriter.BuildColumnArray(records, "label", "string");

        var arr = (string?[])result;
        arr[0].Should().Be("hello");
    }

    // ---- spec 003 US1 (R3.5): per-source, per-data-date objects ----

    private const string Container = "silver";
    private const string ContainerUri = "http://127.0.0.1:10000/devstoreaccount1/silver";
    private static readonly DateTimeOffset Ingested = new(2026, 3, 15, 10, 0, 0, TimeSpan.Zero);

    private static SourceIdentity Source(string url = "https://example.org/pvdaq/9068_ac_power_data.csv") =>
        new(9068, "ac_power", url, "PVDAQ");

    private static CanonicalRecord Rec(DateTimeOffset ts, decimal power = 1m) =>
        new("s1", ts, Ingested, "9068_ac_power", "v2", new Dictionary<string, object> { ["power_w"] = power });

    private static DataDatePartition Part(DateOnly date, params CanonicalRecord[] rows) => new(date, rows);

    private static readonly DateOnly D15 = new(2026, 3, 15);
    private static readonly DateOnly D16 = new(2026, 3, 16);
    private static readonly DateOnly D17 = new(2026, 3, 17);

    private static (SilverWriter Writer, InMemoryBlobContainer Store) NewWriter()
    {
        var store = new InMemoryBlobContainer();
        var containerMock = new Mock<BlobContainerClient>();
        containerMock.SetupGet(c => c.Uri).Returns(new Uri(ContainerUri));
        containerMock.Setup(c => c.GetBlobClient(It.IsAny<string>())).Returns((string name) =>
        {
            var blob = new Mock<BlobClient>();
            // Mirrors the real SDK, whose BlobUriBuilder drops a trailing slash from the blob name.
            blob.SetupGet(b => b.Uri).Returns(new Uri($"{ContainerUri}/{name.TrimEnd('/')}"));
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
            blob.Setup(b => b.DeleteIfExistsAsync(
                    It.IsAny<DeleteSnapshotsOption>(), It.IsAny<BlobRequestConditions>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(Response.FromValue(store.Delete(name), Mock.Of<Response>())));
            return blob.Object;
        });
        var service = new Mock<BlobServiceClient>();
        service.Setup(s => s.GetBlobContainerClient(Container)).Returns(containerMock.Object);
        return (new SilverWriter(service.Object, Container, NullLogger<SilverWriter>.Instance), store);
    }

    private static Task<SilverWriteResult> Write(
        SilverWriter w, SourceIdentity src, IReadOnlyList<DataDatePartition> parts, params DateOnly[] previous) =>
        w.WriteAsync(src, parts, previous, BuildMapping(), CancellationToken.None);

    [Fact]
    public async Task WriteAsync_RootUri_EndsWithSlashAndResolvesRelativeBlobPath()
    {
        var (writer, _) = NewWriter();
        var src = Source();

        var result = await Write(writer, src, [Part(D15, Rec(new(2026, 3, 15, 8, 0, 0, TimeSpan.Zero)))]);

        result.RootUri.AbsoluteUri.Should().EndWith("/");
        var resolved = new Uri(result.RootUri, $"2026-03-15/{src.SourceObjectId}.parquet");
        resolved.Should().Be(new Uri($"{ContainerUri}/9068_ac_power/2026-03-15/{src.SourceObjectId}.parquet"));
    }

    [Fact]
    public async Task WriteAsync_ObjectName_IsDatasetDateSourceObjectId()
    {
        var (writer, store) = NewWriter();
        var src = Source();

        await Write(writer, src, [Part(D15, Rec(new(2026, 3, 15, 8, 0, 0, TimeSpan.Zero)))]);

        store.List().Should().Equal($"9068_ac_power/2026-03-15/{src.SourceObjectId}.parquet");
    }

    [Fact]
    public async Task WriteAsync_TwoSourcesSameDatasetAndDate_BothSurvive()
    {
        var (writer, store) = NewWriter();
        var a = Source("https://example.org/a.csv");
        var b = Source("https://example.org/b.csv");
        var part = Part(D15, Rec(new(2026, 3, 15, 8, 0, 0, TimeSpan.Zero)));

        await Write(writer, a, [part]);
        await Write(writer, b, [part]);

        store.List().Should().HaveCount(2)
            .And.Contain($"9068_ac_power/2026-03-15/{a.SourceObjectId}.parquet")
            .And.Contain($"9068_ac_power/2026-03-15/{b.SourceObjectId}.parquet");
    }

    [Fact]
    public async Task WriteAsync_Rerun_ReplacesOnlyItsOwnObject()
    {
        var (writer, store) = NewWriter();
        var a = Source("https://example.org/a.csv");
        var b = Source("https://example.org/b.csv");
        await Write(writer, a, [Part(D15, Rec(new(2026, 3, 15, 8, 0, 0, TimeSpan.Zero), 1m))]);
        await Write(writer, b, [Part(D15, Rec(new(2026, 3, 15, 9, 0, 0, TimeSpan.Zero), 2m))]);
        var bName = $"9068_ac_power/2026-03-15/{b.SourceObjectId}.parquet";
        var bBefore = store.Get(bName)!;

        await Write(writer, a, [Part(D15, Rec(new(2026, 3, 15, 8, 0, 0, TimeSpan.Zero), 99m))], D15);

        store.List().Should().HaveCount(2);
        store.Get(bName)!.ETag.Should().Be(bBefore.ETag, "the other source's object is untouched");
    }

    [Fact]
    public async Task WriteAsync_StalePreviousPartitions_AreDeleted_NewOnesKept()
    {
        var (writer, store) = NewWriter();
        var src = Source();
        await Write(writer, src,
            [Part(D15, Rec(new(2026, 3, 15, 8, 0, 0, TimeSpan.Zero))), Part(D16, Rec(new(2026, 3, 16, 8, 0, 0, TimeSpan.Zero)))]);

        var result = await Write(writer, src,
            [Part(D16, Rec(new(2026, 3, 16, 8, 0, 0, TimeSpan.Zero))), Part(D17, Rec(new(2026, 3, 17, 8, 0, 0, TimeSpan.Zero)))],
            D15, D16);

        store.List().Should().Equal(
            $"9068_ac_power/2026-03-16/{src.SourceObjectId}.parquet",
            $"9068_ac_power/2026-03-17/{src.SourceObjectId}.parquet");
        result.Partitions.Should().Equal(D16, D17);
        result.RecordCount.Should().Be(2);
    }

    [Fact]
    public async Task WriteAsync_EqualInputTwice_WritesIdenticalBytes()
    {
        var src = Source();
        var parts = new[]
        {
            Part(D15, Rec(new(2026, 3, 15, 8, 0, 0, TimeSpan.Zero), 1.5m), Rec(new(2026, 3, 15, 9, 0, 0, TimeSpan.Zero), 2.5m)),
            Part(D16, Rec(new(2026, 3, 16, 8, 0, 0, TimeSpan.Zero), 3.5m)),
        };
        var (w1, s1) = NewWriter();
        var (w2, s2) = NewWriter();

        await Write(w1, src, parts);
        await Write(w2, src, parts);

        s1.List().Should().Equal(s2.List());
        foreach (var name in s1.List())
            s1.Get(name)!.Content.Should().Equal(s2.Get(name)!.Content);
    }

    [Fact]
    public async Task WriteAsync_WritesOneRowGroupPerObject_WithRowsInGivenOrder()
    {
        var (writer, store) = NewWriter();
        var src = Source();
        await Write(writer, src,
            [Part(D15, Rec(new(2026, 3, 15, 8, 0, 0, TimeSpan.Zero), 1m), Rec(new(2026, 3, 15, 9, 0, 0, TimeSpan.Zero), 2m))]);

        using var ms = new MemoryStream(store.Get($"9068_ac_power/2026-03-15/{src.SourceObjectId}.parquet")!.Content);
        using var reader = await ParquetReader.CreateAsync(ms);
        reader.RowGroupCount.Should().Be(1);
        using var rg = reader.OpenRowGroupReader(0);
        rg.RowCount.Should().Be(2);
        var col = await rg.ReadColumnAsync(reader.Schema.DataFields.First(f => f.Name == "power_w"));
        ((decimal?[])col.Data).Should().Equal(1m, 2m);
    }

    [Fact]
    public async Task WriteAsync_ReturnsDatasetPrefixAsRootUri()
    {
        var (writer, _) = NewWriter();

        var result = await Write(writer, Source(), [Part(D15, Rec(new(2026, 3, 15, 8, 0, 0, TimeSpan.Zero)))]);

        result.RootUri.Should().Be(new Uri($"{ContainerUri}/9068_ac_power/"));
    }

    [Fact]
    public async Task WriteAsync_ZeroRows_WritesNothing_ButDeletesStaleObjects()
    {
        var (writer, store) = NewWriter();
        var src = Source();
        await Write(writer, src, [Part(D15, Rec(new(2026, 3, 15, 8, 0, 0, TimeSpan.Zero)))]);

        var result = await Write(writer, src, [], D15);

        store.IsEmpty.Should().BeTrue();
        result.Partitions.Should().BeEmpty();
        result.RecordCount.Should().Be(0);
        result.RootUri.Should().Be(new Uri($"{ContainerUri}/9068_ac_power/"));
    }
}
