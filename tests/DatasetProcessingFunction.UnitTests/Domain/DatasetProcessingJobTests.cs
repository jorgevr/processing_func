using DatasetProcessingFunction.Domain.Aggregates;
using DatasetProcessingFunction.Domain.Enums;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Domain.ValueObjects;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Domain;

public sealed class DatasetProcessingJobTests
{
    private static DatasetProcessingJob CreateJob() =>
        new(new DatasetId("dataset-001"), "vendor-abc", "v2",
            new Uri("abfss://raw@store.dfs.core.windows.net/data.csv"));

    private static RawRecord Raw(int index) =>
        new(index, new Dictionary<string, string> { ["ts"] = "2026-03-15T10:00:00Z" });

    private static RejectedRow Rejected(int index) =>
        new(Raw(index), new RowRejection(index - 1, ReasonCodes.TypeMismatch));

    private static ValidationResult Partition(int accepted, int rejected, int duplicates = 0, int? sourceRows = null)
    {
        var acc = Enumerable.Range(1, accepted).Select(Raw).ToList();
        var rej = Enumerable.Range(accepted + 1, rejected).Select(Rejected).ToList();
        return new ValidationResult(sourceRows ?? accepted + rejected + duplicates, acc, rej, duplicates);
    }

    private static DatasetProcessingJob ValidatedJob(ValidationResult result)
    {
        var job = CreateJob();
        job.BeginParsing();
        job.RecordParsed([]);
        job.RecordValidated(result);
        return job;
    }

    [Fact]
    public void Constructor_SetsInitialStatusToReceived()
    {
        var job = CreateJob();
        job.Status.Should().Be(ProcessingStatus.Received);
        job.Id.Value.Should().Be("dataset-001");
        job.VendorId.Should().Be("vendor-abc");
        job.SchemaVersion.Should().Be("v2");
    }

    [Fact]
    public void Constructor_NullId_Throws() =>
        ((Action)(() => new DatasetProcessingJob(null!, "v", "v2",
            new Uri("abfss://raw@s.dfs.core.windows.net/d")))).Should().Throw<ArgumentNullException>();

    [Fact]
    public void Constructor_EmptyVendorId_Throws() =>
        ((Action)(() => new DatasetProcessingJob(new DatasetId("id"), "", "v2",
            new Uri("abfss://raw@s.dfs.core.windows.net/d")))).Should().Throw<ArgumentException>();

    [Fact]
    public void BeginParsing_TransitionsToParsing()
    {
        var job = CreateJob();
        job.BeginParsing();
        job.Status.Should().Be(ProcessingStatus.Parsing);
    }

    [Fact]
    public void RecordParsed_SetsRawRecordsAndTransitionsToValidating()
    {
        var job = CreateJob();
        job.BeginParsing();

        job.RecordParsed([Raw(1)]);

        job.Status.Should().Be(ProcessingStatus.Validating);
        job.RawRecords.Should().HaveCount(1);
    }

    [Fact]
    public void RecordValidated_AcceptsThePartitionedResult_EvenWithRejectedRows()
    {
        var result = Partition(accepted: 2, rejected: 1);

        var job = ValidatedJob(result);

        job.ValidationResult.Should().BeSameAs(result);
        job.Status.Should().Be(ProcessingStatus.Reconciling);
    }

    [Fact]
    public void RecordValidated_FileRejection_MovesToFileQuarantined()
    {
        var result = new ValidationResult(3, [], [], 0, new FileRejection(ReasonCodes.SchemaValidationFailed, "column missing"));

        var job = ValidatedJob(result);

        job.Status.Should().Be(ProcessingStatus.FileQuarantined);
        job.ValidationResult!.FileRejection.Should().NotBeNull();
    }

    [Fact]
    public void RecordReconciled_WhenSourceEqualsSilverPlusQuarantinePlusDuplicates_Passes()
    {
        var result = Partition(accepted: 5, rejected: 3, duplicates: 2);
        var job = ValidatedJob(result);

        job.RecordReconciled(Reconciliation.From(result));

        job.Status.Should().Be(ProcessingStatus.Transforming);
        job.Reconciliation.Should().Be(new Reconciliation(10, 5, 3, 2));
    }

    [Fact]
    public void RecordReconciled_OnMismatch_Throws_LeavesFailedAndRecordsNoOutputs()
    {
        var result = Partition(accepted: 5, rejected: 3, duplicates: 1, sourceRows: 10);
        var job = ValidatedJob(result);

        var act = () => job.RecordReconciled(Reconciliation.From(result));

        act.Should().Throw<InvariantViolationException>()
            .Which.SourceRows.Should().Be(10);
        job.Status.Should().Be(ProcessingStatus.Failed);
        job.Reconciliation.Should().BeNull();
        job.CanonicalRecords.Should().BeEmpty();
        job.SilverPath.Should().BeNull();
    }

    [Fact]
    public void RecordTransformed_SetsCanonicalRecordsAndTransitionsToWriting()
    {
        var result = Partition(0, 0);
        var job = ValidatedJob(result);
        job.RecordReconciled(Reconciliation.From(result));

        job.RecordTransformed([]);

        job.Status.Should().Be(ProcessingStatus.Writing);
    }

    [Fact]
    public void RecordWritten_SetsSilverPathAndTransitionsToCompleted()
    {
        var result = Partition(0, 0);
        var job = ValidatedJob(result);
        job.RecordReconciled(Reconciliation.From(result));
        job.RecordTransformed([]);
        var silverPath = new Uri("https://store.blob.core.windows.net/silver/9068_ac_power/");

        job.RecordWritten(silverPath);

        job.Status.Should().Be(ProcessingStatus.Completed);
        job.SilverPath.Should().Be(silverPath);
    }

    [Fact]
    public void Fail_TransitionsToFailed()
    {
        var job = CreateJob();
        job.Fail();
        job.Status.Should().Be(ProcessingStatus.Failed);
    }
}
