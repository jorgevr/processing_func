using System.Text;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Exceptions;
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

/// <summary>T021 / T090: quarantine writer (R3.2).</summary>
public sealed class QuarantineWriterTests
{
    private const string Container = "quarantine";
    private const string ContainerUri = "http://127.0.0.1:10000/devstoreaccount1/quarantine";
    private const string Traceparent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
    private static readonly Guid Correlation = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly DateTimeOffset At = new(2026, 3, 15, 8, 0, 0, TimeSpan.Zero);

    private static SourceIdentity Source(string url = "https://oedi.example/9068/ac_power.csv") =>
        new(9068, "ac_power", url, "PVDAQ");

    private static QuarantineRequest FileRequest(
        SourceIdentity? source = null, int version = 1, string code = "EMPTY_DATASET", string traceparent = Traceparent,
        IReadOnlyDictionary<string, object?>? detail = null) =>
        new(source ?? Source(), version, "http://bronze/9068/x.csv", QuarantineScope.File, code, Correlation,
            traceparent, At, SchemaVersion: "v2", MappingVersion: "v1", Detail: detail,
            Data: Encoding.UTF8.GetBytes("a,b\n1,2\n"));

    private static QuarantineRequest RowRequest(int rows, int? count = null, SourceIdentity? source = null) =>
        new(source ?? Source(), 1, "http://bronze/9068/x.csv", QuarantineScope.Row, "SCHEMA_VALIDATION_FAILED",
            Correlation, Traceparent, At, RecordCount: count ?? rows,
            Rows: Enumerable.Range(0, rows).Select(i => new QuarantineRowFailure(i, "TYPE_MISMATCH", "power", "NumericParse", "bad")).ToList(),
            Data: Encoding.UTF8.GetBytes("a,b,_row_index,_reason_code\n"));

    private static (QuarantineWriter Writer, InMemoryBlobContainer Store, Mock<BlobServiceClient> Service) NewWriter()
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
            blob.Setup(b => b.DeleteIfExistsAsync(
                    It.IsAny<DeleteSnapshotsOption>(), It.IsAny<BlobRequestConditions>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(Response.FromValue(store.Delete(name), Mock.Of<Response>())));
            return blob.Object;
        });
        var service = new Mock<BlobServiceClient>();
        service.Setup(s => s.GetBlobContainerClient(Container)).Returns(containerMock.Object);

        var provider = new Mock<ResiliencePipelineProvider<string>>();
        provider.Setup(p => p.GetPipeline("quarantine-write")).Returns(ResiliencePipeline.Empty);

        var validator = VendoredContractValidator.FromEmbeddedResource(
            typeof(VendoredContractValidator).Assembly, QuarantineWriter.EmbeddedResourceName);
        return (new QuarantineWriter(service.Object, Container, validator, provider.Object,
            NullLogger<QuarantineWriter>.Instance), store, service);
    }

    private static string Prefix(SourceIdentity s, int v) => $"{s.DatasetId}/{s.SourceObjectId}/v{v}/";

    [Fact]
    public async Task FileScope_WritesExactlyReasonJsonAndSourceCsv()
    {
        var (writer, store, _) = NewWriter();
        var src = Source();

        await writer.WriteAsync(writer.Prepare(FileRequest(src)));

        store.List().Should().BeEquivalentTo([Prefix(src, 1) + "reason.json", Prefix(src, 1) + "source.csv"]);
        store.GetText(Prefix(src, 1) + "source.csv").Should().Be("a,b\n1,2\n");
    }

    [Fact]
    public async Task ReasonJson_CarriesIdentityTraceAndOpenDetail()
    {
        var (writer, store, _) = NewWriter();
        var src = Source();

        var result = await writer.WriteAsync(writer.Prepare(FileRequest(
            src, detail: new Dictionary<string, object?> { ["detected_encoding"] = "utf-16", ["n"] = 3 })));

        using var doc = JsonDocument.Parse(store.GetText(Prefix(src, 1) + "reason.json")!);
        var r = doc.RootElement;
        r.GetProperty("reason_code").GetString().Should().Be("EMPTY_DATASET");
        r.GetProperty("scope").GetString().Should().Be("file");
        r.GetProperty("quarantined_by").GetString().Should().Be("processing-func");
        r.GetProperty("quarantined_at").GetString().Should().StartWith("2026-03-15T08:00:00");
        r.GetProperty("correlation_id").GetString().Should().Be(Correlation.ToString());
        r.GetProperty("traceparent").GetString().Should().Be(Traceparent);
        r.GetProperty("schema_version").GetString().Should().Be("v2");
        r.GetProperty("mapping_version").GetString().Should().Be("v1");
        r.TryGetProperty("record_count", out _).Should().BeFalse();
        r.GetProperty("detail").GetProperty("detected_encoding").GetString().Should().Be("utf-16");
        r.GetProperty("data_path").GetString().Should().Be($"{ContainerUri}/{Prefix(src, 1)}source.csv");

        var s = r.GetProperty("source");
        s.GetProperty("source_vendor").GetString().Should().Be("PVDAQ");
        s.GetProperty("site_id").GetInt64().Should().Be(9068);
        s.GetProperty("device_id").ValueKind.Should().Be(JsonValueKind.Null);
        s.GetProperty("category").GetString().Should().Be("ac_power");
        s.GetProperty("source_uri").GetString().Should().Be("http://bronze/9068/x.csv");
        s.GetProperty("version").GetInt32().Should().Be(1);

        result.ReasonUri.Should().Be(new Uri($"{ContainerUri}/{Prefix(src, 1)}reason.json"));
    }

    [Fact]
    public void SchemaAndMappingVersion_AreOmittedWhenUnresolved()
    {
        var (writer, _, _) = NewWriter();

        var json = writer.Prepare(FileRequest() with { SchemaVersion = null, MappingVersion = null }).ReasonJson;

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.TryGetProperty("schema_version", out _).Should().BeFalse();
        doc.RootElement.TryGetProperty("mapping_version", out _).Should().BeFalse();
    }

    [Fact]
    public async Task RowScope_StatesRecordCount_WritesRowsCsv()
    {
        var (writer, store, _) = NewWriter();
        var src = Source();

        await writer.WriteAsync(writer.Prepare(RowRequest(3)));

        store.List().Should().BeEquivalentTo([Prefix(src, 1) + "reason.json", Prefix(src, 1) + "rows.csv"]);
        using var doc = JsonDocument.Parse(store.GetText(Prefix(src, 1) + "reason.json")!);
        doc.RootElement.GetProperty("record_count").GetInt32().Should().Be(3);
        doc.RootElement.GetProperty("rows").GetArrayLength().Should().Be(3);
    }

    [Fact]
    public void RowScope_CapsRowsAt100_ButKeepsTheTrueCount()
    {
        var (writer, _, _) = NewWriter();

        var json = writer.Prepare(RowRequest(rows: 250)).ReasonJson;

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("rows").GetArrayLength().Should().Be(100);
        doc.RootElement.GetProperty("record_count").GetInt32().Should().Be(250);
    }

    [Fact]
    public void RowScope_WithoutRecordCount_ThrowsBeforeAnyBlobIsTouched()
    {
        var (writer, store, _) = NewWriter();

        var act = () => writer.Prepare(RowRequest(2) with { RecordCount = null });

        act.Should().Throw<QuarantineRecordInvalidException>()
            .Which.Reason.Should().Be("QuarantineRecordInvalid");
        store.IsEmpty.Should().BeTrue();
    }

    // T050 (R3.8, R3.2): a record built inside the processing span carries that span's trace.
    [Fact]
    public async Task ReasonJson_Traceparent_BelongsToTheProcessingTrace()
    {
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = s => s.Name == DatasetProcessingFunction.Domain.Telemetry.DatasetActivitySource.Source.Name,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        DatasetProcessingFunction.Application.Tracing.TraceContext.TryParse(Traceparent, out var parent).Should().BeTrue();

        var (writer, store, _) = NewWriter();
        var src = Source();
        using var span = DatasetProcessingFunction.Domain.Telemetry.DatasetActivitySource.Source.StartActivity(
            "dataset.process", System.Diagnostics.ActivityKind.Consumer, parent)!;

        await writer.WriteAsync(writer.Prepare(FileRequest(
            src, traceparent: DatasetProcessingFunction.Application.Tracing.TraceContext.FormatCurrent(Traceparent))));

        using var doc = JsonDocument.Parse(store.GetText(Prefix(src, 1) + "reason.json")!);
        var recorded = doc.RootElement.GetProperty("traceparent").GetString()!;
        recorded.Split('-')[1].Should().Be(span.TraceId.ToHexString()).And.Be("0af7651916cd43dd8448eb211c80319c");
        recorded.Split('-')[2].Should().Be(span.SpanId.ToHexString());
    }

    [Theory]
    [InlineData("00-00000000000000000000000000000000-b7ad6b7169203331-01")]
    [InlineData("not-a-traceparent")]
    public void InvalidTraceparent_IsNeverWritten(string traceparent)
    {
        var (writer, store, _) = NewWriter();

        var act = () => writer.Prepare(FileRequest(traceparent: traceparent));

        act.Should().Throw<QuarantineRecordInvalidException>();
        store.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void QuarantineRecordInvalidException_IsADeterministicDefect() =>
        new QuarantineRecordInvalidException(["x"]).Should().BeAssignableTo<DeterministicDefectException>();

    [Fact]
    public async Task Rewriting_AVersion_ReplacesOnlyItsOwnPrefix()
    {
        var (writer, store, _) = NewWriter();
        var a = Source("https://oedi.example/a.csv");
        var b = Source("https://oedi.example/b.csv");
        await writer.WriteAsync(writer.Prepare(RowRequest(2, source: a)));
        await writer.WriteAsync(writer.Prepare(FileRequest(a, version: 2)));
        await writer.WriteAsync(writer.Prepare(FileRequest(b, version: 1)));
        var before = store.List();

        // Reprocess v1 of "a" as a file-level quarantine: the stale rows.csv must go.
        await writer.WriteAsync(writer.Prepare(FileRequest(a, version: 1)));

        store.List(Prefix(a, 1)).Should().BeEquivalentTo([Prefix(a, 1) + "reason.json", Prefix(a, 1) + "source.csv"]);
        store.List(Prefix(a, 2)).Should().HaveCount(2);
        store.List(Prefix(b, 1)).Should().HaveCount(2);
        store.Count.Should().Be(before.Count);
    }

    [Fact]
    public async Task TwoSourcesAndTwoVersions_DoNotOverwriteEachOther()
    {
        var (writer, store, _) = NewWriter();
        var a = Source("https://oedi.example/a.csv");
        var b = Source("https://oedi.example/b.csv");

        await writer.WriteAsync(writer.Prepare(FileRequest(a, 1)));
        await writer.WriteAsync(writer.Prepare(FileRequest(a, 2)));
        await writer.WriteAsync(writer.Prepare(FileRequest(b, 1)));

        store.Count.Should().Be(6);
    }

    // T090: the vocabulary is open, no enum or message contract is consulted.
    [Fact]
    public async Task UnknownReasonCode_FlowsThroughUnchanged()
    {
        var (writer, store, _) = NewWriter();
        var src = Source();

        await writer.WriteAsync(writer.Prepare(FileRequest(src, code: "UNMAPPED_SCHEMA")));

        using var doc = JsonDocument.Parse(store.GetText(Prefix(src, 1) + "reason.json")!);
        doc.RootElement.GetProperty("reason_code").GetString().Should().Be("UNMAPPED_SCHEMA");
    }

    [Theory]
    [InlineData("lowercase_code")]
    [InlineData("AB")]
    public void ReasonCodeBreakingThePattern_IsRejectedByPrepare(string code)
    {
        var (writer, store, _) = NewWriter();

        var act = () => writer.Prepare(FileRequest(code: code));

        act.Should().Throw<QuarantineRecordInvalidException>();
        store.IsEmpty.Should().BeTrue();
    }

    // ---- T044: row scope built from the rejected rows (R3.4, research D8, D13) ----

    private static RejectedRow Rejected(int parserIndex, string code, params (string Key, string Value)[] fields) =>
        new(new RawRecord(parserIndex, fields.ToDictionary(f => f.Key, f => f.Value)),
            new RowRejection(parserIndex - 1, code, "pwr_kw", "NumericParse", "bad value"));

    private static RowQuarantineRequest RowsRequest(SourceIdentity? source = null, params RejectedRow[] rows) =>
        new(source ?? Source(), 1, "http://bronze/9068/x.csv", rows, Correlation, Traceparent, At,
            SchemaVersion: "v2", MappingVersion: "v1");

    [Fact]
    public async Task WriteRowsAsync_WritesRowsCsvVerbatimWithRowIndexAndReasonCode_AndRowScopeReason()
    {
        var (writer, store, _) = NewWriter();
        var src = Source();
        var request = RowsRequest(src,
            Rejected(3, "TYPE_MISMATCH", ("ts", "2026-03-15T10:02:00Z"), ("sid", "site, \"one\""), ("pwr_kw", "n/a")),
            Rejected(2, "TYPE_MISMATCH", ("ts", "2026-03-15T10:01:00Z"), ("sid", "site-1"), ("pwr_kw", "")));

        var result = await writer.WriteRowsAsync(writer.PrepareRows(request));

        store.List().Should().BeEquivalentTo([Prefix(src, 1) + "reason.json", Prefix(src, 1) + "rows.csv"]);
        store.GetText(Prefix(src, 1) + "rows.csv").Should().Be(
            "ts,sid,pwr_kw,_row_index,_reason_code\n" +
            "2026-03-15T10:01:00Z,site-1,,1,TYPE_MISMATCH\n" +
            "2026-03-15T10:02:00Z,\"site, \"\"one\"\"\",n/a,2,TYPE_MISMATCH\n");

        using var doc = JsonDocument.Parse(store.GetText(Prefix(src, 1) + "reason.json")!);
        var r = doc.RootElement;
        r.GetProperty("scope").GetString().Should().Be("row");
        r.GetProperty("reason_code").GetString().Should().Be("TYPE_MISMATCH");
        r.GetProperty("record_count").GetInt32().Should().Be(2);
        r.GetProperty("data_path").GetString().Should().Be($"{ContainerUri}/{Prefix(src, 1)}rows.csv");
        var rows = r.GetProperty("rows");
        rows.GetArrayLength().Should().Be(2);
        rows[0].GetProperty("row_index").GetInt32().Should().Be(1);
        rows[0].GetProperty("field").GetString().Should().Be("pwr_kw");
        rows[0].GetProperty("rule").GetString().Should().Be("NumericParse");
        result.ReasonUri.Should().Be(new Uri($"{ContainerUri}/{Prefix(src, 1)}reason.json"));
    }

    [Fact]
    public void PrepareRows_MixedReasons_UseSchemaValidationFailedAsTheRecordCode_AndKeepPerRowCodes()
    {
        var (writer, _, _) = NewWriter();

        var prepared = writer.PrepareRows(RowsRequest(null,
            Rejected(1, "TYPE_MISMATCH", ("a", "1")),
            Rejected(2, "VALUE_OUT_OF_RANGE", ("a", "2"))));

        using var doc = JsonDocument.Parse(prepared.ReasonJson);
        doc.RootElement.GetProperty("reason_code").GetString().Should().Be("SCHEMA_VALIDATION_FAILED");
        doc.RootElement.GetProperty("rows").EnumerateArray()
            .Select(e => e.GetProperty("reason_code").GetString())
            .Should().Equal("TYPE_MISMATCH", "VALUE_OUT_OF_RANGE");
        prepared.Scope.Should().Be(QuarantineScope.Row);
    }

    [Fact]
    public void PrepareRows_CapsListedRowsAt100_ButKeepsTheTrueCountAndAllRowsInTheCsv()
    {
        var (writer, _, _) = NewWriter();
        var rows = Enumerable.Range(1, 150).Select(i => Rejected(i, "TYPE_MISMATCH", ("a", i.ToString()))).ToArray();

        var prepared = writer.PrepareRows(RowsRequest(null, rows));

        using var doc = JsonDocument.Parse(prepared.ReasonJson);
        doc.RootElement.GetProperty("record_count").GetInt32().Should().Be(150);
        doc.RootElement.GetProperty("rows").GetArrayLength().Should().Be(100);
        Encoding.UTF8.GetString(prepared.Data.Span).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Should().HaveCount(151);
    }

    [Fact]
    public void PrepareRows_WithNoRejectedRows_Throws()
    {
        var (writer, _, _) = NewWriter();

        var act = () => writer.PrepareRows(RowsRequest(null));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task WriteRowsAsync_RefusesAFilePreparedRecord()
    {
        var (writer, store, _) = NewWriter();

        var act = () => writer.WriteRowsAsync(writer.Prepare(FileRequest()));

        await act.Should().ThrowAsync<ArgumentException>();
        store.IsEmpty.Should().BeTrue();
    }
}
