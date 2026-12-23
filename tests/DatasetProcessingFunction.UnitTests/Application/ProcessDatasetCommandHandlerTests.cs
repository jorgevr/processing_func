using System.Diagnostics;
using DatasetProcessingFunction.Application.Commands;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Application.Events;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Domain.Telemetry;
using DatasetProcessingFunction.Domain.ValueObjects;
using DatasetProcessingFunction.Infrastructure.Storage;
using DatasetProcessingFunction.UnitTests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DatasetProcessingFunction.UnitTests.Application;

public sealed class ProcessDatasetCommandHandlerTests
{
    private readonly Mock<IDatasetReader> _readerMock = new();
    private readonly Mock<ISilverWriter> _writerMock = new();
    private readonly Mock<IQuarantineWriter> _quarantineMock = new();
    private readonly Mock<ISchemaRegistry> _registryMock = new();
    private readonly Mock<IDatasetValidatedPublisher> _publisherMock = new();
    private readonly List<DatasetValidatedEvent> _prepared = [];
    private readonly List<DatasetValidatedEvent> _published = [];
    private readonly Mock<IProcessingMetricsEmitter> _metricsEmitterMock = new();
    private readonly Mock<IQualityRecordWriter> _qualityMock = new();
    private readonly List<QualityAssessment> _assessments = [];
    private readonly List<string> _order = [];
    private readonly StateBlobFake _stateBlobs = new();
    private readonly MutableTimeProvider _clock = new(new DateTimeOffset(2026, 3, 15, 10, 0, 0, TimeSpan.Zero));
    private static readonly Uri QualityUri = new("https://store.blob.core.windows.net/silver/_quality/9068_ac_power/abc/v1.json");

    public ProcessDatasetCommandHandlerTests()
    {
        _qualityMock.Setup(q => q.Prepare(It.IsAny<QualityAssessment>()))
            .Returns((QualityAssessment a) =>
            {
                _assessments.Add(a);
                _order.Add("quality.prepare");
                return new PreparedQualityRecord(a.Source, a.Version, "{}", QualityUri);
            });
        _publisherMock.Setup(p => p.Prepare(It.IsAny<DatasetValidatedEvent>()))
            .Returns((DatasetValidatedEvent e) =>
            {
                _prepared.Add(e);
                _order.Add("event.prepare");
                return new PreparedDatasetValidatedEvent(e, "{}");
            });
        _publisherMock.Setup(p => p.PublishAsync(It.IsAny<PreparedDatasetValidatedEvent>(), It.IsAny<CancellationToken>()))
            .Returns((PreparedDatasetValidatedEvent e, CancellationToken _) =>
            {
                _published.Add(e.Event);
                _order.Add("event.publish");
                return Task.CompletedTask;
            });
        _qualityMock.Setup(q => q.WriteAsync(It.IsAny<PreparedQualityRecord>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                _order.Add("quality.write");
                return Task.FromResult(QualityUri);
            });
    }

    private ProcessDatasetCommandHandler BuildHandler(DataQualityValidator? validator = null) =>
        new(_readerMock.Object, _writerMock.Object, _quarantineMock.Object, _registryMock.Object,
            _publisherMock.Object, new CsvParserService(), new SchemaTransformer(),
            validator ?? new DataQualityValidator(), new RecordEnricher(), _metricsEmitterMock.Object,
            _qualityMock.Object, new QualityAssessor(),
            new BlobProcessingStateStore(_stateBlobs.Service, StateBlobFake.ContainerName, TimeSpan.FromSeconds(300),
                _clock, StateBlobFake.Pipelines(), NullLogger<BlobProcessingStateStore>.Instance),
            NullLogger<ProcessDatasetCommandHandler>.Instance, _clock);

    private static ProcessDatasetCommand BuildCommand() => TestCommands.Create(
        "vendor-abc-20260315-001",
        new Uri("abfss://raw@store.dfs.core.windows.net/datasets/vendor-abc/20260315/data.csv"),
        "vendor-abc",
        "v2",
        "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");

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

    [Fact]
    public async Task Handle_ValidDataset_CallsSilverWriterOnce()
    {
        var csvContent = "ts,sid,pwr_kw\n2026-03-15T10:00:00Z,site-1,10.0\n";
        var csvBytes = System.Text.Encoding.UTF8.GetBytes(csvContent);

        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SilverWriteResult(new Uri("https://onelake.dfs.fabric.microsoft.com/bronze/data.parquet"), [], 0));

        var result = await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        result.Should().BeOfType<ProcessDatasetResult.Published>();
        _writerMock.Verify(w => w.WriteAsync(
            It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private void SetupQuarantine(List<QuarantineRequest> captured)
    {
        _quarantineMock.Setup(q => q.Prepare(It.IsAny<QuarantineRequest>()))
            .Returns((QuarantineRequest r) =>
            {
                captured.Add(r);
                return new PreparedQuarantine(r.Source, r.Version, r.Scope, "{}", r.Data);
            });
        _quarantineMock.Setup(q => q.WriteAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QuarantineWriteResult(new Uri("https://store.blob.core.windows.net/quarantine/x/reason.json")));
    }

    [Theory]
    [InlineData("ts,sid,pwr_kw\n", "EMPTY_DATASET")]
    [InlineData("ts,sid,pwr_kw\n2026-03-15T10:00:00Z,\"site-1,10.0\n", "UNPARSEABLE_CSV")]
    public async Task Handle_FileLevelDefect_ReturnsQuarantinedFile_WithSourceBytes(string csv, string expectedCode)
    {
        await AssertQuarantinedFileAsync(System.Text.Encoding.UTF8.GetBytes(csv), expectedCode);
    }

    [Fact]
    public async Task Handle_Utf16File_ReturnsQuarantinedFile_UnsupportedEncoding()
    {
        var bytes = System.Text.Encoding.Unicode.GetPreamble()
            .Concat(System.Text.Encoding.Unicode.GetBytes("ts,sid,pwr_kw\n2026-03-15T10:00:00Z,site-1,10.0\n"))
            .ToArray();

        await AssertQuarantinedFileAsync(bytes, "UNSUPPORTED_ENCODING");
    }

    private async Task AssertQuarantinedFileAsync(byte[] fileBytes, string expectedCode)
    {
        var captured = new List<QuarantineRequest>();
        SetupQuarantine(captured);
        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(fileBytes));

        var result = await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        result.Should().Be(new ProcessDatasetResult.QuarantinedFile(expectedCode, QualityUri));
        captured.Should().ContainSingle();
        var request = captured[0];
        request.Scope.Should().Be(QuarantineScope.File);
        request.ReasonCode.Should().Be(expectedCode);
        request.Data.ToArray().Should().Equal(fileBytes);
        request.Version.Should().Be(1);
        request.Traceparent.Should().Be("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        _quarantineMock.Verify(q => q.WriteAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()), Times.Once);
        _writerMock.VerifyNoOtherCalls();
        _published.Should().BeEmpty();
    }

    // T048 (R3.8): dataset.process is a Consumer-kind child of the inbound traceparent.
    [Fact]
    public async Task Handle_StartsProcessActivityInInboundTrace()
    {
        var started = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == TestActivitySourceNames.Processing,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = started.Add,
        };
        ActivitySource.AddActivityListener(listener);

        var csvBytes = System.Text.Encoding.UTF8.GetBytes("ts,sid,pwr_kw\n2026-03-15T10:00:00Z,site-1,10.0\n");
        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SilverWriteResult(new Uri("https://onelake.dfs.fabric.microsoft.com/bronze/data.parquet"), [], 0));

        await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        var root = started.Single(a => a.OperationName == "dataset.process" && a.TraceId.ToHexString() == "4bf92f3577b34da6a3ce929d0e0e4736");
        root.TraceId.ToHexString().Should().Be("4bf92f3577b34da6a3ce929d0e0e4736");
        root.ParentSpanId.ToHexString().Should().Be("00f067aa0ba902b7");
        root.Kind.Should().Be(ActivityKind.Consumer);
    }

    // T053 (R3.8, R3.2): quarantine records carry the processing span's trace context.
    [Fact]
    public async Task Handle_QuarantineRecord_TraceparentIsInTheProcessingTrace()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == TestActivitySourceNames.Processing,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        var captured = new List<QuarantineRequest>();
        SetupQuarantine(captured);
        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(System.Text.Encoding.UTF8.GetBytes("ts,sid,pwr_kw\n")));

        await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        var traceparent = captured.Should().ContainSingle().Subject.Traceparent;
        traceparent.Should().StartWith("00-4bf92f3577b34da6a3ce929d0e0e4736-");
        traceparent.Should().NotBe("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"); // the span is the processing span
    }

    private void SetupHappyPath(string csv = "ts,sid,pwr_kw\n2026-03-15T10:00:00Z,site-1,10.0\n")
    {
        var csvBytes = System.Text.Encoding.UTF8.GetBytes(csv);
        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                _order.Add("silver.write");
                return Task.FromResult(new SilverWriteResult(new Uri("https://store.blob.core.windows.net/silver/9068_ac_power/"), [], 0));
            });
        SetupQuarantine([]);
    }

    // T065 (R3.9, R3.8)
    [Fact]
    public async Task Handle_ValidDataset_PublishesOneEvent_ThatIsTheSamePreparedBeforeTheFirstWrite()
    {
        SetupHappyPath();

        await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        _published.Should().ContainSingle();
        _published[0].Should().BeSameAs(_prepared.Single());
        _order.Should().Equal("quality.prepare", "event.prepare", "silver.write", "quality.write", "event.publish");
    }

    [Fact]
    public async Task Handle_ValidDataset_EventCarriesPartitionRoot_RecordCount_QualityRef_AndInboundCorrelation()
    {
        SetupHappyPath();
        var command = BuildCommand();

        await BuildHandler().Handle(command, CancellationToken.None);

        var evt = _published.Should().ContainSingle().Subject;
        evt.SilverPath.AbsoluteUri.Should().Be("https://store.blob.core.windows.net/silver/9068_ac_power/");
        evt.RecordCount.Should().Be(1);
        evt.QualityRef.Should().Be(QualityUri);
        evt.CorrelationId.Should().Be(command.CorrelationId);
        evt.DatasetId.Should().Be("9068_ac_power");
        evt.SourceVendor.Should().Be("vendor-abc");
        evt.SchemaVersion.Should().Be("v2");
        evt.Id.Should().Be(EventIdFactory.ForDatasetValidated(command.EventId));
    }

    [Fact]
    public async Task Handle_SilverWriteFails_PublishesNothing()
    {
        SetupHappyPath();
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("boom"));

        var act = async () => await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        await act.Should().ThrowAsync<IOException>();
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_QualityWriteFails_PublishesNothing()
    {
        SetupHappyPath();
        _qualityMock.Setup(q => q.WriteAsync(It.IsAny<PreparedQualityRecord>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("boom"));

        var act = async () => await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        await act.Should().ThrowAsync<IOException>();
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_FileLevelQuarantine_PublishesNothing_AndPreparesNoEvent()
    {
        var captured = new List<QuarantineRequest>();
        SetupQuarantine(captured);
        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(System.Text.Encoding.UTF8.GetBytes("ts,sid,pwr_kw\n")));

        await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        _prepared.Should().BeEmpty();
        _published.Should().BeEmpty();
    }

    // T097 (R3.9): Prepare builds and validates both records before the first write.
    [Fact]
    public async Task Handle_QualityRecordInvalid_Throws_WithNothingWrittenOrPublished()
    {
        SetupHappyPath();
        _qualityMock.Setup(q => q.Prepare(It.IsAny<QualityAssessment>()))
            .Throws(new QualityRecordInvalidException(["series: required"]));

        var act = async () => await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        await act.Should().ThrowAsync<QualityRecordInvalidException>();
        _order.Should().BeEmpty();
        _prepared.Should().BeEmpty();
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_OutboundEventInvalid_Throws_WithNothingWrittenOrPublished()
    {
        SetupHappyPath();
        _publisherMock.Setup(p => p.Prepare(It.IsAny<DatasetValidatedEvent>()))
            .Throws(new OutboundEventInvalidException(["data.silver_path: pattern mismatch"]));

        var act = async () => await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        await act.Should().ThrowAsync<OutboundEventInvalidException>();
        _order.Should().Equal("quality.prepare");
        _published.Should().BeEmpty();
        _quarantineMock.Verify(q => q.WriteRowsAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()), Times.Never);
        _qualityMock.Verify(q => q.WriteAsync(It.IsAny<PreparedQualityRecord>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_ValidDataset_EmitsProcessingMetrics()
    {
        var csvContent = "ts,sid,pwr_kw\n2026-03-15T10:00:00Z,site-1,10.0\n";
        var csvBytes = System.Text.Encoding.UTF8.GetBytes(csvContent);

        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SilverWriteResult(new Uri("https://onelake.dfs.fabric.microsoft.com/bronze/data.parquet"), [], 0));

        await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        _metricsEmitterMock.Verify(m => m.Emit(It.Is<ProcessingMetrics>(pm =>
            pm.DatasetId == "vendor-abc-20260315-001" &&
            pm.RecordsProcessed == 1 &&
            pm.ValidationPassCount == 1 &&
            pm.ValidationFailCount == 0)), Times.Once);
    }

    [Fact]
    public async Task Handle_PartialRejection_StartsWriteSpans_AndEmitsRowsInAndQuarantineByReason()
    {
        var emitter = new Mock<IProcessingMetricsEmitter>();
        var rig = new ProcessingRig(emitter.Object);
        // its own trace id: a listener on this source changes the span ids other (parallel) suites record
        const string traceId = "5b8aa5a2d2c872e8321cf37308d69df2";
        var cmd = rig.Add(1, "aaa", ("2026-03-15", "10.0"), ("2026-03-15", "abc")) with
        {
            TraceParent = $"00-{traceId}-051581bf3cb55c13-01",
        };

        var spans = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == TestActivitySourceNames.Processing,
            Sample = (ref ActivityCreationOptions<ActivityContext> o) =>
                o.Parent.TraceId.ToString() == traceId ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStarted = a =>
            {
                if (a.TraceId.ToString() == traceId)
                    lock (spans) spans.Add(a.OperationName);
            }
        };
        ActivitySource.AddActivityListener(listener);

        await rig.Handler.Handle(cmd, CancellationToken.None);

        spans.Should().Contain(["dataset.quarantine.write", "dataset.quality.write", "dataset.state.write"]);
        emitter.Verify(m => m.Emit(It.Is<ProcessingMetrics>(pm =>
            pm.RowsIn == 2 && pm.RecordsProcessed == 1 && pm.ValidationFailCount == 1 &&
            pm.QuarantineByReason != null && pm.QuarantineByReason.Values.Sum() == 1 &&
            pm.SilverPath != null)), Times.Once);
    }

    [Fact]
    public async Task Handle_DuplicateEvent_RecordsNoOpByCause()
    {
        var emitter = new Mock<IProcessingMetricsEmitter>();
        var rig = new ProcessingRig(emitter.Object);
        var cmd = rig.Add(1, "aaa", ("2026-03-15", "10.0"));

        await rig.Handler.Handle(cmd, CancellationToken.None);
        await rig.Handler.Handle(cmd, CancellationToken.None);

        emitter.Verify(e => e.RecordNoOp(cmd.DatasetId, "duplicate_event"), Times.Once);
    }

    [Fact]
    public async Task Handle_HigherVersionMeetsLiveClaim_RecordsASourceClaimConflict()
    {
        var emitter = new Mock<IProcessingMetricsEmitter>();
        var rig = new ProcessingRig(emitter.Object);
        var v1 = rig.Add(1, "aaa", ("2026-03-15", "10.0"));
        var v2 = rig.Add(2, "bbb", ("2026-03-15", "11.0"));
        rig.OnPublish = async _ =>
        {
            rig.OnPublish = null;
            var busy = async () => await rig.Handler.Handle(v2, CancellationToken.None);
            await busy.Should().ThrowAsync<SourceBusyException>();
        };

        await rig.Handler.Handle(v1, CancellationToken.None);

        emitter.Verify(e => e.RecordSourceClaimConflict(v2.DatasetId), Times.Once);
    }

    [Fact]
    public async Task Handle_UnknownSchema_ThrowsUnknownSchemaException()
    {
        // Registry returns null → handler throws UnknownSchemaException (FR-016)
        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync((VendorSchemaMapping?)null);

        var act = async () => await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        await act.Should().ThrowAsync<DatasetProcessingFunction.Domain.Exceptions.UnknownSchemaException>();
        _writerMock.Verify(w => w.WriteAsync(
            It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()), Times.Never);
        _metricsEmitterMock.Verify(m => m.Emit(It.IsAny<ProcessingMetrics>()), Times.Never);
    }

    [Fact]
    public async Task Handle_ValidDataset_StartsExpectedActivitySpans()
    {
        var csvContent = "ts,sid,pwr_kw\n2026-03-15T10:00:00Z,site-1,10.0\n";
        var csvBytes = System.Text.Encoding.UTF8.GetBytes(csvContent);

        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SilverWriteResult(new Uri("https://onelake.dfs.fabric.microsoft.com/bronze/data.parquet"), [], 0));

        var recordedSpans = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == TestActivitySourceNames.Processing,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = a => recordedSpans.Add(a.OperationName)
        };
        ActivitySource.AddActivityListener(listener);

        await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        recordedSpans.Should().Contain("dataset.csv.parse");
        recordedSpans.Should().Contain("dataset.validation.run");
        recordedSpans.Should().Contain("dataset.transform");
        recordedSpans.Should().Contain("dataset.silver.write");
    }

    [Fact]
    public async Task Handle_ValidDataset_RootSpanHasCorrelationIdTag()
    {
        var csvContent = "ts,sid,pwr_kw\n2026-03-15T10:00:00Z,site-1,10.0\n";
        var csvBytes = System.Text.Encoding.UTF8.GetBytes(csvContent);
        const string correlationId = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";

        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SilverWriteResult(new Uri("https://onelake.dfs.fabric.microsoft.com/bronze/data.parquet"), [], 0));

        Activity? rootSpan = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == TestActivitySourceNames.Processing,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = a => { if (a.OperationName == "dataset.process") rootSpan = a; }
        };
        ActivitySource.AddActivityListener(listener);

        await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        rootSpan.Should().NotBeNull();
        rootSpan!.Tags.Should().Contain(t => t.Key == "correlation_id" && t.Value == correlationId);
    }

    [Fact]
    public async Task Handle_ValidDataset_WriteAsyncReceivesVendorSchemaMapping()
    {
        var csvContent = "ts,sid,pwr_kw\n2026-03-15T10:00:00Z,site-1,10.0\n";
        var csvBytes = System.Text.Encoding.UTF8.GetBytes(csvContent);
        var mapping = BuildMapping();

        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(mapping);
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SilverWriteResult(new Uri("https://onelake.dfs.fabric.microsoft.com/bronze/data.parquet"), [], 0));

        await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        // Verify WriteAsync was called with the same mapping object returned from the registry (FR-017b)
        _writerMock.Verify(w => w.WriteAsync(
            It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(),
            mapping,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_GuidFallbackCorrelationId_ProcessesNormally_SpanTagPresent()
    {
        // FR-003: when CorrelationId was absent on the event, ProcessDatasetFunction generates a Guid
        // and passes it to the command. The handler must process normally and tag the span.
        var guidCorrelationId = Guid.NewGuid().ToString();
        var csvContent = "ts,sid,pwr_kw\n2026-03-15T10:00:00Z,site-1,10.0\n";
        var csvBytes = System.Text.Encoding.UTF8.GetBytes(csvContent);

        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SilverWriteResult(new Uri("https://onelake.dfs.fabric.microsoft.com/bronze/data.parquet"), [], 0));

        var command = TestCommands.Create(
            "vendor-abc-20260315-001",
            new Uri("abfss://raw@store.dfs.core.windows.net/datasets/vendor-abc/20260315/data.csv"),
            "vendor-abc", "v2", guidCorrelationId);

        Activity? rootSpan = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == TestActivitySourceNames.Processing,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = a => { if (a.OperationName == "dataset.process") rootSpan = a; }
        };
        ActivitySource.AddActivityListener(listener);

        var result = await BuildHandler().Handle(command, CancellationToken.None);

        result.Should().BeOfType<ProcessDatasetResult.Published>("processing should succeed regardless of CorrelationId format");
        rootSpan.Should().NotBeNull();
        rootSpan!.Tags.Should().Contain(t => t.Key == "correlation_id" && t.Value == guidCorrelationId);
    }

    [Fact]
    public async Task Handle_TwoDateFixture_YieldsExactlyTwoPartitions_AndRerunChangesNothing()
    {
        var csvBytes = System.Text.Encoding.UTF8.GetBytes(
            "ts,sid,pwr_kw\n" +
            "2026-03-15T23:59:59Z,site-1,1.0\n" +
            "2026-03-16T00:00:00Z,site-1,2.0\n" +
            "2026-03-16T00:05:00Z,site-1,3.0\n");
        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(csvBytes));

        var calls = new List<(SourceIdentity Source, IReadOnlyList<DataDatePartition> Parts, IReadOnlyList<DateOnly> Previous)>();
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(),
                It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .Callback((SourceIdentity s, IReadOnlyList<DataDatePartition> p, IReadOnlyList<DateOnly> prev, VendorSchemaMapping _, CancellationToken _) =>
                calls.Add((s, p, prev)))
            .ReturnsAsync((SourceIdentity s, IReadOnlyList<DataDatePartition> p, IReadOnlyList<DateOnly> _, VendorSchemaMapping _, CancellationToken _) =>
                new SilverWriteResult(new Uri($"https://x/silver/{s.DatasetId}/"), p.Select(x => x.Date).ToList(), p.Sum(x => x.Records.Count)));

        var first = await BuildHandler().Handle(BuildCommand(), CancellationToken.None);
        // A re-run of the same version with a new event and different content: it is reprocessed, and the
        // writer is given the partitions the first run recorded (T076).
        var second = await BuildHandler().Handle(
            BuildCommand() with { EventId = NewEventId(), FileHash = "changed" }, CancellationToken.None);

        calls.Should().HaveCount(2);
        calls[0].Previous.Should().BeEmpty();
        calls[1].Previous.Should().Equal(new DateOnly(2026, 3, 15), new DateOnly(2026, 3, 16));
        foreach (var c in calls)
        {
            c.Parts.Select(p => p.Date).Should().Equal(new DateOnly(2026, 3, 15), new DateOnly(2026, 3, 16));
            c.Parts.Select(p => p.Records.Count).Should().Equal(1, 2);
            c.Source.DatasetId.Should().Be("9068_ac_power");
            c.Source.SourceObjectId.Should().Be(new SourceIdentity(9068, "ac_power",
                BuildCommand().SourceUrl, "").SourceObjectId);
            c.Parts.SelectMany(p => p.Records).Should().OnlyContain(r => r.IngestionTime == BuildCommand().IngestionTimestamp);
        }
        calls[0].Parts.Select(p => (p.Date, p.Records.Count))
            .Should().Equal(calls[1].Parts.Select(p => (p.Date, p.Records.Count)));
        first.Should().BeOfType<ProcessDatasetResult.Published>().Which.RecordCount.Should().Be(3);
        second.Should().BeOfType<ProcessDatasetResult.Published>().Which.RecordCount.Should().Be(3);
    }

    // ---- T037: row-level quarantine, the invariant and the order of the handler (R3.4, R3.2) ----

    private const string Header = "ts,sid,pwr_kw\n";
    private readonly InMemoryBlobContainer _store = new();
    private readonly List<string> _calls = [];
    private readonly List<RowQuarantineRequest> _rowRequests = [];
    private readonly List<IReadOnlyList<DataDatePartition>> _silverPartitions = [];

    private void Source(string csvBody)
    {
        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        var bytes = System.Text.Encoding.UTF8.GetBytes(Header + csvBody);
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(bytes));

        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(),
                It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SourceIdentity s, IReadOnlyList<DataDatePartition> p, IReadOnlyList<DateOnly> _, VendorSchemaMapping _, CancellationToken _) =>
            {
                _calls.Add("silver");
                _silverPartitions.Add(p);
                foreach (var part in p) _store.Put($"silver/{s.DatasetId}/{part.Date:yyyy-MM-dd}.parquet", "x");
                return new SilverWriteResult(new Uri($"https://x/silver/{s.DatasetId}/"), p.Select(x => x.Date).ToList(), p.Sum(x => x.Records.Count));
            });

        _quarantineMock.Setup(q => q.PrepareRows(It.IsAny<RowQuarantineRequest>()))
            .Returns((RowQuarantineRequest r) =>
            {
                _calls.Add("prepare-rows");
                _rowRequests.Add(r);
                return new PreparedQuarantine(r.Source, r.Version, QuarantineScope.Row, "{}", new byte[] { 1 });
            });
        _quarantineMock.Setup(q => q.WriteRowsAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PreparedQuarantine p, CancellationToken _) =>
            {
                _calls.Add("quarantine-rows");
                _store.Put($"quarantine/{p.Source.DatasetId}/reason.json", "x");
                return new QuarantineWriteResult(new Uri("https://store/quarantine/x/reason.json"));
            });
    }

    [Fact]
    public async Task Handle_K0_NothingQuarantined_AllRowsToSilver_NoQuarantineCall()
    {
        Source("2026-03-15T10:00:00Z,site-1,1\n2026-03-15T10:01:00Z,site-1,2\n");

        var result = await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        result.Should().BeOfType<ProcessDatasetResult.Published>().Which.RecordCount.Should().Be(2);
        _calls.Should().Equal("silver");
        _quarantineMock.Verify(q => q.PrepareRows(It.IsAny<RowQuarantineRequest>()), Times.Never);
        _quarantineMock.Verify(q => q.WriteRowsAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_PartialRejection_SilverGetsNMinusK_QuarantineGetsK_AndTheRunCompletes()
    {
        Source("2026-03-15T10:00:00Z,site-1,1\n" +
               "2026-03-15T10:01:00Z,site-1,abc\n" +
               ",site-1,3\n" +
               "2026-03-15T10:03:00Z,site-1,4\n");

        var result = await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        result.Should().BeOfType<ProcessDatasetResult.Published>().Which.RecordCount.Should().Be(2);
        _silverPartitions.Should().ContainSingle().Which.Sum(p => p.Records.Count).Should().Be(2);
        var request = _rowRequests.Should().ContainSingle().Subject;
        request.Rejected.Select(r => r.Row.RowIndex).Should().Equal(2, 3);
        request.Rejected.Select(r => r.Why.ReasonCode).Should().Equal("TYPE_MISMATCH", "MISSING_REQUIRED_FIELD");
        request.Version.Should().Be(1);
        request.Traceparent.Should().Be("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        _metricsEmitterMock.Verify(m => m.Emit(It.Is<ProcessingMetrics>(pm =>
            pm.RecordsProcessed == 2 && pm.ValidationPassCount == 2 && pm.ValidationFailCount == 2)), Times.Once);
    }

    [Fact]
    public async Task Handle_AllRowsRejected_NothingInSilver_NQuarantined_PublishedWithZeroRecords()
    {
        Source("2026-03-15T10:00:00Z,site-1,abc\n2026-03-15T10:01:00Z,site-1,def\n");

        var result = await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        result.Should().BeOfType<ProcessDatasetResult.Published>().Which.RecordCount.Should().Be(0);
        _silverPartitions.Should().ContainSingle().Which.Should().BeEmpty();
        _rowRequests.Should().ContainSingle().Which.Rejected.Should().HaveCount(2);
        _published.Should().ContainSingle().Which.RecordCount.Should().Be(0);
    }

    [Fact]
    public async Task Handle_ConflictingDuplicates_AreQuarantinedAsDuplicateConflict_IdenticalOnesAreDropped()
    {
        Source("2026-03-15T10:00:00Z,site-1,1\n" +
               "2026-03-15T10:00:00Z,site-1,1\n" +
               "2026-03-15T10:01:00Z,site-1,5\n" +
               "2026-03-15T10:01:00Z,site-1,6\n");

        var result = await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        result.Should().BeOfType<ProcessDatasetResult.Published>().Which.RecordCount.Should().Be(1);
        _rowRequests.Should().ContainSingle().Which.Rejected
            .Should().OnlyContain(r => r.Why.ReasonCode == "DUPLICATE_CONFLICT").And.HaveCount(2);
    }

    [Fact]
    public async Task Handle_PreparesTheRowRecordBeforeTheFirstWrite_ThenSilverThenQuarantine()
    {
        Source("2026-03-15T10:00:00Z,site-1,1\n2026-03-15T10:01:00Z,site-1,abc\n");

        await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        _calls.Should().Equal("prepare-rows", "silver", "quarantine-rows");
    }

    private sealed class DroppingValidator : DataQualityValidator
    {
        public override ValidationResult Validate(IReadOnlyList<RawRecord> records, VendorSchemaMapping mapping)
        {
            var real = base.Validate(records, mapping);
            // A defective validator that silently loses a row: the partition no longer adds up.
            return real with { Accepted = real.Accepted.Skip(1).ToList() };
        }
    }

    [Fact]
    public async Task Handle_ReconciliationMismatch_ThrowsInvariantViolation_AndLeavesNoOutput()
    {
        Source("2026-03-15T10:00:00Z,site-1,1\n2026-03-15T10:01:00Z,site-1,2\n2026-03-15T10:02:00Z,site-1,abc\n");

        var act = async () => await BuildHandler(new DroppingValidator()).Handle(BuildCommand(), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<InvariantViolationException>()).Which;
        (thrown.SourceRows, thrown.Accepted, thrown.Rejected, thrown.IdenticalDuplicates).Should().Be((3, 1, 1, 0));
        _store.IsEmpty.Should().BeTrue("a mismatch is found before the first write");
        _calls.Should().BeEmpty();
        _published.Should().BeEmpty();
        _metricsEmitterMock.Verify(m => m.Emit(It.IsAny<ProcessingMetrics>()), Times.Never);
    }

    [Fact]
    public async Task Handle_InvalidReasonJson_ThrowsQuarantineRecordInvalid_AndLeavesNoOutput()
    {
        Source("2026-03-15T10:00:00Z,site-1,1\n2026-03-15T10:01:00Z,site-1,abc\n");
        _quarantineMock.Setup(q => q.PrepareRows(It.IsAny<RowQuarantineRequest>()))
            .Throws(new QuarantineRecordInvalidException(["traceparent: does not match"]));

        var act = async () => await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        await act.Should().ThrowAsync<QuarantineRecordInvalidException>();
        _store.IsEmpty.Should().BeTrue("the record is validated before silver is written");
        _writerMock.Verify(w => w.WriteAsync(
            It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(),
            It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()), Times.Never);
        _quarantineMock.Verify(q => q.WriteRowsAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_MappedColumnMissingFromHeader_QuarantinesTheWholeFileAsSchemaValidationFailed()
    {
        var captured = new List<QuarantineRequest>();
        SetupQuarantine(captured);
        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        var bytes = System.Text.Encoding.UTF8.GetBytes("ts,sid\n2026-03-15T10:00:00Z,site-1\n");
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(bytes));

        var result = await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        result.Should().Be(new ProcessDatasetResult.QuarantinedFile("SCHEMA_VALIDATION_FAILED", QualityUri));
        captured.Should().ContainSingle().Which.Scope.Should().Be(QuarantineScope.File);
        captured[0].Data.ToArray().Should().Equal(bytes);
        _writerMock.VerifyNoOtherCalls();
    }
    // ---- US8 (T058, T062): quality record ----

    private void SetupSilverAndQuarantine()
    {
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(),
                It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                _order.Add("silver.write");
                return Task.FromResult(new SilverWriteResult(new Uri("https://store.blob.core.windows.net/silver/9068_ac_power/"), [], 0));
            });
        _quarantineMock.Setup(q => q.PrepareRows(It.IsAny<RowQuarantineRequest>()))
            .Returns((RowQuarantineRequest r) =>
            {
                _order.Add("quarantine.prepare");
                return new PreparedQuarantine(r.Source, r.Version, QuarantineScope.Row, "{}", default);
            });
        _quarantineMock.Setup(q => q.Prepare(It.IsAny<QuarantineRequest>()))
            .Returns((QuarantineRequest r) =>
            {
                _order.Add("quarantine.prepare");
                return new PreparedQuarantine(r.Source, r.Version, r.Scope, "{}", r.Data);
            });
        _quarantineMock.Setup(q => q.WriteRowsAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                _order.Add("quarantine.write");
                return Task.FromResult(new QuarantineWriteResult(new Uri("https://store.blob.core.windows.net/quarantine/x/reason.json")));
            });
        _quarantineMock.Setup(q => q.WriteAsync(It.IsAny<PreparedQuarantine>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                _order.Add("quarantine.write");
                return Task.FromResult(new QuarantineWriteResult(new Uri("https://store.blob.core.windows.net/quarantine/x/reason.json")));
            });
    }

    private void SetupSource(string csv, VendorSchemaMapping? mapping = null)
    {
        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(mapping ?? BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(csv)));
    }

    // T058 (R3.9 / brief FR-12): deterministic, no AI/ML dependency, declared frequency flows end to end.
    [Fact]
    public async Task Handle_ProducesQualityWithoutAnyNetworkOrMlDependency_AndDeclaredFrequencyFlowsThrough()
    {
        SetupSilverAndQuarantine();
        var mapping = BuildMapping();
        mapping.ExpectedFrequencyMinutes = 15;
        SetupSource(
            "ts,sid,pwr_kw\n2026-03-15T10:00:00Z,s,1\n2026-03-15T10:05:00Z,s,1\n2026-03-15T10:10:00Z,s,1\n2026-03-15T10:15:00Z,s,1\n",
            mapping);

        var result = await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        var published = result.Should().BeOfType<ProcessDatasetResult.Published>().Subject;
        published.QualityUri.Should().Be(QualityUri);
        var series = _assessments.Should().ContainSingle().Which.Series.Should().ContainSingle().Which;
        series.FrequencySource.Should().Be(FrequencySource.Declared);
        series.ExpectedFrequencyMinutes.Should().Be(15);
        series.InferredFrequencyMinutes.Should().Be(5);
        series.FrequencyMismatch.Should().BeTrue();

        // No HTTP client, no AI/ML package anywhere in the handler's reach.
        typeof(ProcessDatasetCommandHandler).GetConstructors().Single().GetParameters()
            .Select(p => p.ParameterType.FullName)
            .Should().NotContain(n => n!.Contains("HttpClient") || n.Contains("IHttpClientFactory"));
        foreach (var assembly in new[] { typeof(ProcessDatasetCommandHandler).Assembly, typeof(QualityAssessor).Assembly })
        {
            assembly.GetReferencedAssemblies().Select(a => a.Name!)
                .Should().NotContain(n => n.StartsWith("Microsoft.ML", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("OpenAI", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("Azure.AI", StringComparison.OrdinalIgnoreCase)
                    || n.StartsWith("Anthropic", StringComparison.OrdinalIgnoreCase)
                    || n.Contains("System.Net.Http", StringComparison.OrdinalIgnoreCase));
        }
    }

    // T062: assessed and validated in Prepare, before the first write; written after silver and quarantine.
    [Fact]
    public async Task Handle_PreparesQualityBeforeTheFirstWrite_AndWritesItAfterSilverAndQuarantine()
    {
        SetupSilverAndQuarantine();
        SetupSource("ts,sid,pwr_kw\n2026-03-15T10:00:00Z,s,1\n2026-03-15T10:05:00Z,s,notanumber\n");

        await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        _order.Should().Equal(
            "quarantine.prepare", "quality.prepare", "event.prepare", "silver.write", "quarantine.write", "quality.write", "event.publish");
    }

    [Fact]
    public async Task Handle_InvalidQualityRecord_ThrowsBeforeAnyWrite()
    {
        SetupSilverAndQuarantine();
        _qualityMock.Setup(q => q.Prepare(It.IsAny<QualityAssessment>()))
            .Throws(new QualityRecordInvalidException(["series[0]/mapping_version: bad"]));
        SetupSource("ts,sid,pwr_kw\n2026-03-15T10:00:00Z,s,1\n2026-03-15T10:05:00Z,s,notanumber\n");

        var act = () => BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        (await act.Should().ThrowAsync<QualityRecordInvalidException>()).Which.Reason.Should().Be("QualityRecordInvalid");
        _order.Should().NotContain(["silver.write", "quarantine.write", "quality.write"]);
        _writerMock.VerifyNoOtherCalls();
        _qualityMock.Verify(q => q.WriteAsync(It.IsAny<PreparedQualityRecord>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_FileLevelQuarantine_StillWritesTheQualityRecord_AfterTheQuarantine()
    {
        SetupSilverAndQuarantine();
        SetupSource("ts,sid,pwr_kw\n");

        var result = await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        result.Should().Be(new ProcessDatasetResult.QuarantinedFile("EMPTY_DATASET", QualityUri));
        _order.Should().Equal("quarantine.prepare", "quality.prepare", "quarantine.write", "quality.write");
        var a = _assessments.Should().ContainSingle().Which;
        a.Outcome.Should().Be(QualityOutcome.QuarantinedFile);
        a.FileReasonCode.Should().Be("EMPTY_DATASET");
        a.Counts.Silver.Should().Be(0);
        a.Series.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_FileLevelQuarantine_InvalidQualityRecord_WritesNothing()
    {
        SetupSilverAndQuarantine();
        _qualityMock.Setup(q => q.Prepare(It.IsAny<QualityAssessment>()))
            .Throws(new QualityRecordInvalidException(["x"]));
        SetupSource("ts,sid,pwr_kw\n");

        var act = () => BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        await act.Should().ThrowAsync<QualityRecordInvalidException>();
        _order.Should().NotContain("quarantine.write");
    }

    [Fact]
    public async Task Handle_MissingMappedColumn_FileRejection_RecordsKnownRowCount()
    {
        SetupSilverAndQuarantine();
        SetupSource("ts,sid\n2026-03-15T10:00:00Z,s\n2026-03-15T10:05:00Z,s\n");

        var result = await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        result.Should().Be(new ProcessDatasetResult.QuarantinedFile("SCHEMA_VALIDATION_FAILED", QualityUri));
        _assessments.Single().Counts.Should().Be(new QualityCounts(2, 0, 2, 0));
    }

    // T091 / T092: blank cells of accepted rows only, per column.
    [Fact]
    public async Task Handle_BlankCellCounts_CoverAcceptedRowsOnly()
    {
        SetupSilverAndQuarantine();
        SetupSource(
            "ts,sid,pwr_kw\n" +
            "2026-03-15T10:00:00Z,s,\n" +          // accepted, blank power
            "2026-03-15T10:05:00Z,s,2\n" +
            "2026-03-15T10:10:00Z,s,\n" +          // accepted, blank power
            "not-a-time,s,\n");                    // quarantined: its blank must not count

        await BuildHandler().Handle(BuildCommand(), CancellationToken.None);

        var a = _assessments.Should().ContainSingle().Which;
        a.Counts.Should().Be(new QualityCounts(4, 3, 1, 0));
        a.Series.Single(s => s.Name == "power_w").BlankCellsAsNull.Should().Be(2);
    }

    // ---- T071 (R3.10): the transitions in data-model.md ----

    private static ProcessDatasetCommand Delivery(string eventId, long version, string hash) =>
        BuildCommand() with { EventId = eventId, Version = version, FileHash = hash };

    private static string NewEventId() => Guid.NewGuid().ToString("D");

    private int SilverWrites() => _order.Count(o => o == "silver.write");

    [Fact]
    public async Task Handle_SameEventIdAgain_WritesAndPublishesNothing_AndCompletes()
    {
        SetupHappyPath();
        var command = Delivery(NewEventId(), 1, "aaa");
        await BuildHandler().Handle(command, CancellationToken.None);
        var writesAfterFirst = _stateBlobs.Writes;
        _order.Clear();

        var second = await BuildHandler().Handle(command, CancellationToken.None);

        second.Should().Be(new ProcessDatasetResult.NoOp(NoOpCause.DuplicateEvent));
        _order.Should().BeEmpty();
        _published.Should().ContainSingle();
        _stateBlobs.Writes.Should().Be(writesAfterFirst);
        _readerMock.Verify(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_NewEventId_WithTheHashOfTheLatestSuccessfulVersion_IsAnUnchangedNoOp_AndWritesItsMarker()
    {
        SetupHappyPath();
        await BuildHandler().Handle(Delivery(NewEventId(), 1, "aaa"), CancellationToken.None);
        _order.Clear();
        var again = Delivery(NewEventId(), 2, "aaa");

        var result = await BuildHandler().Handle(again, CancellationToken.None);

        result.Should().Be(new ProcessDatasetResult.NoOp(NoOpCause.UnchangedContent));
        _order.Should().BeEmpty();
        _published.Should().ContainSingle();
        (await new BlobProcessingStateStore(_stateBlobs.Service, StateBlobFake.ContainerName, TimeSpan.FromSeconds(300),
            _clock, StateBlobFake.Pipelines(), NullLogger<BlobProcessingStateStore>.Instance)
            .HasProcessedEventAsync(again.EventId)).Should().BeTrue();
    }

    [Fact]
    public async Task Handle_HashEqualOnlyToAnOlderSupersededVersion_IsReprocessed()
    {
        SetupHappyPath();
        await BuildHandler().Handle(Delivery(NewEventId(), 1, "aaa"), CancellationToken.None); // v1 = A
        await BuildHandler().Handle(Delivery(NewEventId(), 2, "bbb"), CancellationToken.None); // v2 = B
        _order.Clear();

        var third = await BuildHandler().Handle(Delivery(NewEventId(), 3, "aaa"), CancellationToken.None); // v3 = A

        third.Should().BeOfType<ProcessDatasetResult.Published>();
        SilverWrites().Should().Be(1);
        _published.Should().HaveCount(3);
    }

    [Fact]
    public async Task Handle_LowerVersionThanTheLatest_IsASupersededNoOp()
    {
        SetupHappyPath();
        await BuildHandler().Handle(Delivery(NewEventId(), 2, "bbb"), CancellationToken.None);
        _order.Clear();
        var late = Delivery(NewEventId(), 1, "aaa");

        var result = await BuildHandler().Handle(late, CancellationToken.None);

        result.Should().Be(new ProcessDatasetResult.NoOp(NoOpCause.SupersededVersion));
        _order.Should().BeEmpty();
        _published.Should().ContainSingle();
        _stateBlobs.Store.Exists($"_state/events/{late.EventId}.json").Should().BeTrue();
    }

    [Fact]
    public async Task Handle_HashEqualToAVersionThatNeverSucceeded_IsReprocessed()
    {
        SetupHappyPath();
        await BuildHandler().Handle(Delivery(NewEventId(), 1, "aaa"), CancellationToken.None);
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("boom"));
        var failing = async () => await BuildHandler().Handle(Delivery(NewEventId(), 2, "bbb"), CancellationToken.None);
        await failing.Should().ThrowAsync<IOException>(); // v2 = B never succeeds, its claim is left behind
        _clock.Advance(TimeSpan.FromMinutes(6)); // past the 300 s lease
        SetupHappyPath();
        _order.Clear();

        var retry = await BuildHandler().Handle(Delivery(NewEventId(), 3, "bbb"), CancellationToken.None);

        retry.Should().BeOfType<ProcessDatasetResult.Published>();
        SilverWrites().Should().Be(1);
    }

    [Fact]
    public async Task Handle_PassesThePreviousPartitionsOfTheSourceToTheSilverWriter()
    {
        SetupHappyPath();
        var seen = new List<IReadOnlyList<DateOnly>>();
        _writerMock.Setup(w => w.WriteAsync(
                It.IsAny<SourceIdentity>(), It.IsAny<IReadOnlyList<DataDatePartition>>(), It.IsAny<IReadOnlyList<DateOnly>>(), It.IsAny<VendorSchemaMapping>(), It.IsAny<CancellationToken>()))
            .Returns((SourceIdentity _, IReadOnlyList<DataDatePartition> parts, IReadOnlyList<DateOnly> previous, VendorSchemaMapping _, CancellationToken _) =>
            {
                seen.Add(previous);
                return Task.FromResult(new SilverWriteResult(
                    new Uri("https://store.blob.core.windows.net/silver/9068_ac_power/"), parts.Select(p => p.Date).ToList(), 1));
            });

        await BuildHandler().Handle(Delivery(NewEventId(), 1, "aaa"), CancellationToken.None);
        await BuildHandler().Handle(Delivery(NewEventId(), 2, "bbb"), CancellationToken.None);

        seen.Should().HaveCount(2);
        seen[0].Should().BeEmpty();
        seen[1].Should().Equal(new DateOnly(2026, 3, 15));
    }

    [Fact]
    public async Task Handle_FileLevelQuarantine_IsClaimedAndRecordedAsSuccess_SoARedeliveryIsADuplicate()
    {
        var captured = new List<QuarantineRequest>();
        SetupQuarantine(captured);
        _registryMock.Setup(r => r.GetAsync("vendor-abc", "v2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildMapping());
        _readerMock.Setup(r => r.ReadAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(System.Text.Encoding.UTF8.GetBytes("ts,sid,pwr_kw\n")));
        var command = Delivery(NewEventId(), 1, "aaa");

        var first = await BuildHandler().Handle(command, CancellationToken.None);
        var second = await BuildHandler().Handle(command, CancellationToken.None);

        first.Should().BeOfType<ProcessDatasetResult.QuarantinedFile>();
        second.Should().Be(new ProcessDatasetResult.NoOp(NoOpCause.DuplicateEvent));
        captured.Should().ContainSingle();
    }
}
