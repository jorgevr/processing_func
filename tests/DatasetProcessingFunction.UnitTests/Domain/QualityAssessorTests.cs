using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Domain.ValueObjects;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Domain;

/// <summary>T055 / T091: deterministic quality assessment (R3.9, brief FR-11, FR-11a).</summary>
public sealed class QualityAssessorTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid Correlation = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid EventId = Guid.Parse("3f2a7c58-9b1e-4d0a-8f6c-2e5b1a7d9c04");
    private static readonly DateTimeOffset Processed = new(2026, 3, 16, 8, 0, 0, TimeSpan.Zero);

    private static SourceIdentity Source() => new(9068, "ac_power", "https://oedi.example/9068/ac_power.csv", "PVDAQ");

    private static QualityRunInfo Run() => new(Source(), 1, Correlation, EventId, Processed, "v1");

    private static VendorSchemaMapping Mapping(int? declared = null) => new()
    {
        VendorId = "PVDAQ",
        SchemaVersion = "v1",
        ColumnMappings =
        [
            new ColumnMapping("measured_on", "timestamp", "datetime", null),
            new ColumnMapping("power", "power_w", "decimal", null),
            new ColumnMapping("temp", "temp_c", "decimal", null),
            new ColumnMapping("site", "site_id", "string", null),
        ],
        RequiredFields = ["measured_on"],
        ExpectedFrequencyMinutes = declared,
    };

    private static CanonicalRecord Canon(DateTimeOffset ts, decimal? power = 1m, decimal? temp = 20m)
    {
        var fields = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["timestamp"] = ts };
        if (power is { } p) fields["power_w"] = p;
        if (temp is { } t) fields["temp_c"] = t;
        return new CanonicalRecord("9068", ts, Processed, "9068_ac_power", "v1", fields);
    }

    private static RawRecord Raw(int index, string ts) =>
        new(index, new Dictionary<string, string> { ["measured_on"] = ts });

    private static (ValidationResult Validation, IReadOnlyList<DataDatePartition> Partitions) Build(
        IReadOnlyList<CanonicalRecord> records, IReadOnlyList<RejectedRow>? rejected = null,
        int identicalDuplicates = 0, Func<CanonicalRecord, string>? rawTimestamp = null)
    {
        rawTimestamp ??= r => r.Timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        var accepted = records.Select((r, i) => Raw(i + 1, rawTimestamp(r))).ToList();
        var rej = rejected ?? [];
        var validation = new ValidationResult(
            accepted.Count + rej.Count + identicalDuplicates, accepted, rej, identicalDuplicates);
        return (validation, new DataDatePartitioner().Partition(records.Select((r, i) => (i + 1, r)).ToList()));
    }

    private static IReadOnlyDictionary<string, int> NoBlanks => new Dictionary<string, int>();

    private static QualityAssessment Assess(
        IReadOnlyList<CanonicalRecord> records, VendorSchemaMapping? mapping = null,
        IReadOnlyList<RejectedRow>? rejected = null, int duplicates = 0,
        IReadOnlyDictionary<string, int>? blanks = null, Func<CanonicalRecord, string>? rawTimestamp = null)
    {
        var (validation, partitions) = Build(records, rejected, duplicates, rawTimestamp);
        return new QualityAssessor().Assess(Run(), mapping ?? Mapping(), validation, partitions, blanks ?? NoBlanks);
    }

    private static List<CanonicalRecord> Regular(int count, int stepMinutes) =>
        Enumerable.Range(0, count).Select(i => Canon(Start.AddMinutes(i * stepMinutes))).ToList();

    private static SeriesQuality Power(QualityAssessment a) => a.Series.Single(s => s.Name == "power_w");

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(15)]
    [InlineData(30)]
    [InlineData(60)]
    public void RegularSeries_InfersTheStandardStep(int step)
    {
        var series = Power(Assess(Regular(8, step)));

        series.FrequencySource.Should().Be(FrequencySource.Inferred);
        series.InferredFrequencyMinutes.Should().Be(step);
        series.ExpectedFrequencyMinutes.Should().Be(step);
        series.DeclaredFrequencyMinutes.Should().BeNull();
        series.FrequencyMismatch.Should().BeFalse();
        series.MedianIntervalMinutes.Should().Be(step);
        series.TimestampsPresent.Should().Be(8);
        series.TimestampsExpected.Should().Be(8);
        series.CompletenessRatio.Should().Be(1.0);
        series.MappingVersion.Should().Be("v1");
    }

    [Theory]
    [InlineData(7, 5)]   // nearer 5 than 10
    [InlineData(8, 10)]  // nearer 10 than 5
    [InlineData(12, 10)]
    [InlineData(13, 15)]
    [InlineData(45, 30)] // tie between 30 and 60: the smaller step
    [InlineData(22, 15)] // 22 is 7 from 15 and 8 from 30
    [InlineData(1440, 60)] // a daily series snaps to 60 (research D10 caveat)
    public void MedianInterval_SnapsToNearestStep_TiesToTheSmaller(int medianMinutes, int expectedStep)
    {
        var series = Power(Assess(Regular(5, medianMinutes)));

        series.InferredFrequencyMinutes.Should().Be(expectedStep);
        series.MedianIntervalMinutes.Should().Be(medianMinutes);
    }

    [Fact]
    public void InferredFrequency_UsesTheMedian_NotTheMean()
    {
        // intervals 5,5,5,5,120: mean 28, median 5
        var minutes = new[] { 0, 5, 10, 15, 20, 140 };
        var series = Power(Assess(minutes.Select(m => Canon(Start.AddMinutes(m))).ToList()));

        series.InferredFrequencyMinutes.Should().Be(5);
        series.TimestampsPresent.Should().Be(6);
        series.TimestampsExpected.Should().Be(29); // 0..140 step 5
        series.CompletenessRatio.Should().BeApproximately(6d / 29d, 1e-9);
    }

    [Fact]
    public void EvenCountOfIntervals_MedianIsTheMeanOfTheTwoMiddle()
    {
        // intervals 5, 10 -> median 7.5 -> snaps to 10 (7.5 is 2.5 from 5 and 2.5 from 10: tie to smaller = 5)
        var series = Power(Assess([Canon(Start), Canon(Start.AddMinutes(5)), Canon(Start.AddMinutes(15))]));

        series.MedianIntervalMinutes.Should().Be(7.5);
        series.InferredFrequencyMinutes.Should().Be(5);
    }

    [Fact]
    public void DeclaredFrequency_Wins_AndFlagsMismatchWhenInferredDiffers()
    {
        var series = Power(Assess(Regular(6, 5), Mapping(declared: 15)));

        series.FrequencySource.Should().Be(FrequencySource.Declared);
        series.DeclaredFrequencyMinutes.Should().Be(15);
        series.ExpectedFrequencyMinutes.Should().Be(15);
        series.InferredFrequencyMinutes.Should().Be(5);
        series.FrequencyMismatch.Should().BeTrue();
        series.TimestampsExpected.Should().Be(2); // 0..25 minutes at 15 -> 0, 15
    }

    [Fact]
    public void DeclaredFrequency_MatchingInferred_IsNotAMismatch()
    {
        var series = Power(Assess(Regular(6, 15), Mapping(declared: 15)));

        series.FrequencySource.Should().Be(FrequencySource.Declared);
        series.FrequencyMismatch.Should().BeFalse();
        series.CompletenessRatio.Should().Be(1.0);
    }

    [Fact]
    public void DeclaredFrequency_IsAnyPositiveWholeNumber_NotSnapped()
    {
        var series = Power(Assess(Regular(6, 20), Mapping(declared: 20)));

        series.ExpectedFrequencyMinutes.Should().Be(20);
        series.DeclaredFrequencyMinutes.Should().Be(20);
        series.TimestampsExpected.Should().Be(6);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void FewerThanThreeTimestamps_IsUndetermined_WithNullFrequencyAndCompleteness(int count)
    {
        var series = Power(Assess(Regular(count, 5)));

        series.FrequencySource.Should().Be(FrequencySource.Undetermined);
        series.ExpectedFrequencyMinutes.Should().BeNull();
        series.InferredFrequencyMinutes.Should().BeNull();
        series.CompletenessRatio.Should().BeNull();
        series.TimestampsExpected.Should().BeNull();
        series.TimestampsPresent.Should().Be(count);
    }

    [Fact]
    public void FewerThanThreeTimestamps_StaysUndetermined_EvenWhenDeclared()
    {
        var series = Power(Assess(Regular(2, 5), Mapping(declared: 5)));

        series.FrequencySource.Should().Be(FrequencySource.Undetermined);
        series.ExpectedFrequencyMinutes.Should().BeNull();
        series.CompletenessRatio.Should().BeNull();
        series.DeclaredFrequencyMinutes.Should().Be(5);
    }

    [Fact]
    public void Completeness_IsMeasuredOverTheSeriesOwnRange()
    {
        // power present at 0,5,10,20 (gap at 15); temp present only at 10,15,20 -> own range 10..20
        var records = new List<CanonicalRecord>
        {
            Canon(Start, temp: null),
            Canon(Start.AddMinutes(5), temp: null),
            Canon(Start.AddMinutes(10)),
            Canon(Start.AddMinutes(15), power: null),
            Canon(Start.AddMinutes(20)),
        };

        var a = Assess(records);

        Power(a).TimestampsPresent.Should().Be(4);
        Power(a).TimestampsExpected.Should().Be(5);
        Power(a).CompletenessRatio.Should().BeApproximately(0.8, 1e-9);
        var temp = a.Series.Single(s => s.Name == "temp_c");
        temp.TimestampsPresent.Should().Be(3);
        temp.TimestampsExpected.Should().Be(3);
        temp.CompletenessRatio.Should().Be(1.0);
    }

    [Fact]
    public void BlankCells_DoNotCountAsPresent()
    {
        var records = Regular(6, 5);
        records[2] = Canon(Start.AddMinutes(10), power: null);
        records[3] = Canon(Start.AddMinutes(15), power: null);

        var series = Power(Assess(records));

        series.TimestampsPresent.Should().Be(4);
        series.TimestampsExpected.Should().Be(6);
        series.CompletenessRatio.Should().BeApproximately(4d / 6d, 1e-9);
    }

    [Fact]
    public void Series_AreTheMappedNumericColumns_InMappingOrder()
    {
        var a = Assess(Regular(4, 5));

        a.Series.Select(s => s.Name).Should().Equal("power_w", "temp_c");
    }

    [Fact]
    public void Counts_QuarantineByReason_Range_Partitions_AndOutcome()
    {
        var records = Regular(4, 30);
        var rejected = new List<RejectedRow>
        {
            new(Raw(5, "x"), new RowRejection(4, "TYPE_MISMATCH")),
            new(Raw(6, "x"), new RowRejection(5, "TYPE_MISMATCH")),
            new(Raw(7, "x"), new RowRejection(6, "DUPLICATE_CONFLICT")),
        };

        var a = Assess(records, rejected: rejected, duplicates: 2);

        a.Outcome.Should().Be(QualityOutcome.Silver);
        a.FileReasonCode.Should().BeNull();
        a.Counts.Should().Be(new QualityCounts(Source: 9, Silver: 4, Quarantine: 3, IdenticalDuplicates: 2));
        a.QuarantineByReason.Should().BeEquivalentTo(
            new Dictionary<string, int> { ["TYPE_MISMATCH"] = 2, ["DUPLICATE_CONFLICT"] = 1 });
        a.ObservedRange.Should().Be(new ObservedRange(Start, Start.AddMinutes(90)));
        a.Partitions.Should().Equal(new DateOnly(2026, 3, 15));
        a.SourceClass.Should().Be("historical-static");
        a.Source.SourceVendor.Should().Be("PVDAQ");
        a.Version.Should().Be(1);
        a.CorrelationId.Should().Be(Correlation);
        a.EventId.Should().Be(EventId);
        a.ProcessedAt.Should().Be(Processed);
    }

    [Fact]
    public void PartitionsListEachUtcDataDate()
    {
        var records = new List<CanonicalRecord>
        {
            Canon(new DateTimeOffset(2026, 3, 15, 23, 0, 0, TimeSpan.Zero)),
            Canon(new DateTimeOffset(2026, 3, 16, 1, 0, 0, TimeSpan.Zero)),
            Canon(new DateTimeOffset(2026, 3, 17, 1, 0, 0, TimeSpan.Zero)),
        };

        Assess(records).Partitions.Should().Equal(new DateOnly(2026, 3, 15), new DateOnly(2026, 3, 16), new DateOnly(2026, 3, 17));
    }

    [Fact]
    public void NoAcceptedRows_HasNoRangeNoPartitionsNoSeries_AndTimezoneNotApplicable()
    {
        var rejected = new List<RejectedRow> { new(Raw(1, "x"), new RowRejection(0, "TYPE_MISMATCH")) };

        var a = Assess([], rejected: rejected);

        a.Counts.Should().Be(new QualityCounts(1, 0, 1, 0));
        a.ObservedRange.Should().BeNull();
        a.Partitions.Should().BeEmpty();
        a.Series.Should().BeEmpty();
        a.SourceTimezoneAssumption.Should().Be(TimezoneBasis.NotApplicable);
    }

    [Theory]
    [InlineData("2026-03-15T10:00:00", "2026-03-15T10:05:00", TimezoneBasis.AssumedUtc)]
    [InlineData("2026-03-15 10:00:00", "2026-03-15 10:05:00", TimezoneBasis.AssumedUtc)]
    [InlineData("2026-03-15T10:00:00Z", "2026-03-15T10:05:00Z", TimezoneBasis.ExplicitOffset)]
    [InlineData("2026-03-15T10:00:00+02:00", "2026-03-15T10:05:00-01:00", TimezoneBasis.ExplicitOffset)]
    [InlineData("2026-03-15T10:00:00", "2026-03-15T10:05:00Z", TimezoneBasis.Mixed)]
    public void TimezoneBasis_IsDerivedFromTheRawTimestamps(string first, string second, TimezoneBasis expected)
    {
        var records = new List<CanonicalRecord> { Canon(Start), Canon(Start.AddMinutes(5)) };
        var raws = new Dictionary<CanonicalRecord, string> { [records[0]] = first, [records[1]] = second };

        Assess(records, rawTimestamp: r => raws[r]).SourceTimezoneAssumption.Should().Be(expected);
    }

    [Fact]
    public void NoGapFieldsAreProduced()
    {
        typeof(SeriesQuality).GetProperties().Select(p => p.Name)
            .Should().NotContain(n => n.Contains("Gap", StringComparison.OrdinalIgnoreCase));
        typeof(QualityAssessment).GetProperties().Select(p => p.Name)
            .Should().NotContain(n => n.Contains("Gap", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SameInput_SameOutput()
    {
        var a = Assess(Regular(6, 5));
        var b = Assess(Regular(6, 5));

        a.Should().BeEquivalentTo(b);
    }

    [Fact]
    public void SourceClass_ComesFromTheResolver()
    {
        var (validation, partitions) = Build(Regular(3, 5));
        var assessor = new QualityAssessor(vendor => vendor == "PVDAQ" ? "live-recoverable" : "historical-static");

        assessor.Assess(Run(), Mapping(), validation, partitions, NoBlanks).SourceClass.Should().Be("live-recoverable");
    }

    // ---- file-level (FR-039a) ----

    [Fact]
    public void FileLevel_KnownRowCount_RecordsQuarantineCount_ZeroSilver_NoSeriesNoRange()
    {
        var a = new QualityAssessor().AssessFile(Run(), "SCHEMA_VALIDATION_FAILED", sourceRows: 12);

        a.Outcome.Should().Be(QualityOutcome.QuarantinedFile);
        a.FileReasonCode.Should().Be("SCHEMA_VALIDATION_FAILED");
        a.Counts.Should().Be(new QualityCounts(12, 0, 12, 0));
        a.QuarantineByReason.Should().BeEquivalentTo(new Dictionary<string, int> { ["SCHEMA_VALIDATION_FAILED"] = 12 });
        a.Series.Should().BeEmpty();
        a.Partitions.Should().BeEmpty();
        a.ObservedRange.Should().BeNull();
        a.SourceTimezoneAssumption.Should().Be(TimezoneBasis.NotApplicable);
    }

    [Fact]
    public void FileLevel_EmptyOrUnknownRowCount_HasZeroCounts_AndNoReasonEntry()
    {
        var empty = new QualityAssessor().AssessFile(Run(), "EMPTY_DATASET", sourceRows: 0);
        var unknown = new QualityAssessor().AssessFile(Run(), "UNPARSEABLE_CSV", sourceRows: null);

        foreach (var a in new[] { empty, unknown })
        {
            a.Counts.Should().Be(new QualityCounts(0, 0, 0, 0));
            a.QuarantineByReason.Should().BeEmpty();
        }
    }

    // ---- T091: blank cells ----

    [Fact]
    public void BlankCellsAsNull_AreCopiedPerSeries_AndColumnsWithoutBlanksReportZero()
    {
        var blanks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["power_w"] = 3 };

        var a = Assess(Regular(6, 5), blanks: blanks);

        Power(a).BlankCellsAsNull.Should().Be(3);
        a.Series.Single(s => s.Name == "temp_c").BlankCellsAsNull.Should().Be(0);
    }

    [Fact]
    public void BlankCounts_FromTheTransformer_CountAcceptedRowsOnly_PerColumn()
    {
        var mapping = Mapping();
        RawRecord Row(int i, string ts, string power, string temp) => new(i, new Dictionary<string, string>
        {
            ["measured_on"] = ts,
            ["power"] = power,
            ["temp"] = temp,
            ["site"] = "9068",
        });
        var accepted = new List<RawRecord>
        {
            Row(1, "2026-03-15T00:00:00Z", "", "20"),
            Row(2, "2026-03-15T00:05:00Z", "  ", "21"),
            Row(3, "2026-03-15T00:10:00Z", "3", ""),
            Row(4, "2026-03-15T00:15:00Z", "4", "22"),
        };
        // A quarantined row with blanks is not in the accepted list, so it is never counted.

        var counts = new SchemaTransformer().CountBlankCells(accepted, mapping);

        counts["power_w"].Should().Be(2);
        counts["temp_c"].Should().Be(1);
        counts.Should().NotContainKey("site_id");
        counts.Should().NotContainKey("timestamp");

        var a = Assess(Regular(4, 5), blanks: counts);
        Power(a).BlankCellsAsNull.Should().Be(2);
        a.Series.Single(s => s.Name == "temp_c").BlankCellsAsNull.Should().Be(1);
    }

    [Fact]
    public void BlankCounts_ColumnsWithoutBlanksReportZero_AndAbsentColumnsAreNotBlank()
    {
        var accepted = new List<RawRecord>
        {
            new(1, new Dictionary<string, string> { ["measured_on"] = "2026-03-15T00:00:00Z", ["power"] = "1" }),
        };

        var counts = new SchemaTransformer().CountBlankCells(accepted, Mapping());

        counts["power_w"].Should().Be(0);
        counts.Should().NotContainKey("temp_c"); // column absent from the file: no cell to be blank
    }
}
