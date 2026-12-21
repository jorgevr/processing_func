using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Domain.ValueObjects;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Domain;

/// <summary>T033: the validator returns a partition of accepted and rejected rows (R3.4, research D7, D8).</summary>
public sealed class DataQualityValidatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static DataQualityValidator Sut(int toleranceMinutes = 0) =>
        new(toleranceMinutes, new FixedTimeProvider(Now));

    private static VendorSchemaMapping BuildMapping(
        decimal? minPower = null, decimal? maxPower = null, DateTimeOffset? earliest = null) => new()
        {
            VendorId = "vendor-abc",
            SchemaVersion = "v2",
            Delimiter = ',',
            Encoding = "UTF-8",
            ColumnMappings =
            [
                new ColumnMapping("ts", "timestamp", "datetime", null),
                new ColumnMapping("sid", "site_id", "string", null),
                new ColumnMapping("pwr_kw", "power_w", "decimal", "kw_to_w", minPower, maxPower)
            ],
            RequiredFields = ["ts", "sid"],
            EarliestTimestamp = earliest,
        };

    private static RawRecord Row(int index, string ts, string sid, string pwr) =>
        new(index, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ts"] = ts,
            ["sid"] = sid,
            ["pwr_kw"] = pwr,
        });

    private static void AssertSingleRejection(
        ValidationResult result, string code, string field, int zeroBasedIndex)
    {
        result.FileRejection.Should().BeNull();
        result.Accepted.Should().BeEmpty();
        var rejected = result.Rejected.Should().ContainSingle().Subject;
        rejected.Why.ReasonCode.Should().Be(code);
        rejected.Why.Field.Should().Be(field);
        rejected.Why.RowIndex.Should().Be(zeroBasedIndex);
    }

    [Fact]
    public void Validate_AllRowsValid_AcceptsAll()
    {
        var records = new[]
        {
            Row(1, "2026-03-15T10:00:00Z", "site-1", "100.5"),
            Row(2, "2026-03-15T10:01:00Z", "site-2", "200.0"),
        };

        var result = Sut().Validate(records, BuildMapping());

        result.Accepted.Should().HaveCount(2);
        result.Rejected.Should().BeEmpty();
        result.IdenticalDuplicates.Should().Be(0);
        result.SourceRows.Should().Be(2);
        result.FileRejection.Should().BeNull();
    }

    [Fact]
    public void Validate_MixedRows_PartitionsAcceptedAndRejectedWithPerRowReasons()
    {
        var records = new[]
        {
            Row(1, "2026-03-15T10:00:00Z", "site-1", "1"),
            Row(2, "2026-03-15T10:01:00Z", "site-1", "abc"),
            Row(3, "", "site-1", "3"),
            Row(4, "2026-03-15T10:03:00Z", "site-1", "4"),
        };

        var result = Sut().Validate(records, BuildMapping());

        result.Accepted.Select(r => r.RowIndex).Should().Equal(1, 4);
        result.Rejected.Select(r => (r.Why.RowIndex, r.Why.ReasonCode)).Should().Equal(
            (1, ReasonCodes.TypeMismatch),
            (2, ReasonCodes.MissingRequiredField));
        result.Rejected.Select(r => r.Row.RowIndex).Should().Equal(2, 3);
        result.SourceRows.Should().Be(4);
    }

    [Fact]
    public void Validate_RejectedRowIndex_IsZeroBased()
    {
        var result = Sut().Validate([Row(1, "", "site-1", "1")], BuildMapping());

        result.Rejected.Should().ContainSingle().Which.Why.RowIndex.Should().Be(0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_BlankOptionalNumericCell_IsAcceptedAsNull(string blank)
    {
        var result = Sut().Validate([Row(1, "2026-03-15T10:00:00Z", "site-1", blank)], BuildMapping());

        result.Rejected.Should().BeEmpty();
        result.Accepted.Should().ContainSingle();
    }

    [Fact]
    public void Validate_PresentNonNumericCell_IsTypeMismatch()
    {
        var result = Sut().Validate([Row(1, "2026-03-15T10:00:00Z", "site-1", "n/a")], BuildMapping());

        AssertSingleRejection(result, ReasonCodes.TypeMismatch, "pwr_kw", 0);
        result.Rejected[0].Why.Rule.Should().Be("NumericParse");
    }

    [Fact]
    public void Validate_BelowMinimum_IsValueOutOfRange()
    {
        var result = Sut().Validate(
            [Row(1, "2026-03-15T10:00:00Z", "site-1", "-1")], BuildMapping(minPower: 0, maxPower: 100));

        AssertSingleRejection(result, ReasonCodes.ValueOutOfRange, "pwr_kw", 0);
        result.Rejected[0].Why.Rule.Should().Be("NumericRange");
    }

    [Fact]
    public void Validate_AboveMaximum_IsValueOutOfRange()
    {
        var result = Sut().Validate(
            [Row(1, "2026-03-15T10:00:00Z", "site-1", "100.1")], BuildMapping(minPower: 0, maxPower: 100));

        AssertSingleRejection(result, ReasonCodes.ValueOutOfRange, "pwr_kw", 0);
    }

    [Fact]
    public void Validate_ValueAtBoundary_IsAccepted()
    {
        var records = new[]
        {
            Row(1, "2026-03-15T10:00:00Z", "site-1", "0"),
            Row(2, "2026-03-15T10:01:00Z", "site-1", "100"),
        };

        var result = Sut().Validate(records, BuildMapping(minPower: 0, maxPower: 100));

        result.Accepted.Should().HaveCount(2);
        result.Rejected.Should().BeEmpty();
    }

    [Fact]
    public void Validate_MissingRequiredField_IsMissingRequiredField()
    {
        var result = Sut().Validate([Row(1, "2026-03-15T10:00:00Z", "", "5")], BuildMapping());

        AssertSingleRejection(result, ReasonCodes.MissingRequiredField, "sid", 0);
        result.Rejected[0].Why.Rule.Should().Be("RequiredField");
    }

    [Fact]
    public void Validate_BlankTimestampNotListedAsRequired_IsStillMissingRequiredField()
    {
        var mapping = BuildMapping();
        mapping.RequiredFields = ["sid"];

        var result = Sut().Validate([Row(1, " ", "site-1", "5")], mapping);

        AssertSingleRejection(result, ReasonCodes.MissingRequiredField, "ts", 0);
    }

    [Fact]
    public void Validate_BadTimestamp_IsTimestampUnparseable()
    {
        var result = Sut().Validate([Row(1, "not-a-date", "site-1", "5")], BuildMapping());

        AssertSingleRejection(result, ReasonCodes.TimestampUnparseable, "ts", 0);
    }

    [Fact]
    public void Validate_TimestampAtProcessingTime_IsAcceptedAtZeroTolerance()
    {
        var result = Sut(0).Validate([Row(1, Now.ToString("O"), "site-1", "5")], BuildMapping());

        result.Accepted.Should().ContainSingle();
    }

    [Fact]
    public void Validate_TimestampOneSecondAfterProcessingTime_IsOutOfRangeAtZeroTolerance()
    {
        var result = Sut(0).Validate([Row(1, Now.AddSeconds(1).ToString("O"), "site-1", "5")], BuildMapping());

        AssertSingleRejection(result, ReasonCodes.TimestampOutOfRange, "ts", 0);
    }

    [Fact]
    public void Validate_PositiveTolerance_AcceptsUpToTheBoundaryAndRejectsBeyond()
    {
        var records = new[]
        {
            Row(1, Now.AddMinutes(5).ToString("O"), "site-1", "1"),
            Row(2, Now.AddMinutes(5).AddSeconds(1).ToString("O"), "site-1", "2"),
        };

        var result = Sut(5).Validate(records, BuildMapping());

        result.Accepted.Select(r => r.RowIndex).Should().Equal(1);
        result.Rejected.Should().ContainSingle().Which.Why.ReasonCode.Should().Be(ReasonCodes.TimestampOutOfRange);
    }

    [Fact]
    public void Validate_TimestampBeforeEarliest_IsOutOfRange_AndEarliestItselfIsAccepted()
    {
        var earliest = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var records = new[]
        {
            Row(1, "2019-12-31T23:59:59Z", "site-1", "1"),
            Row(2, "2020-01-01T00:00:00Z", "site-1", "2"),
        };

        var result = Sut().Validate(records, BuildMapping(earliest: earliest));

        result.Accepted.Select(r => r.RowIndex).Should().Equal(2);
        result.Rejected.Should().ContainSingle().Which.Why.ReasonCode.Should().Be(ReasonCodes.TimestampOutOfRange);
    }

    [Fact]
    public void Validate_NoEarliestMapped_AcceptsOldTimestamps()
    {
        var result = Sut().Validate([Row(1, "1970-01-01T00:00:00Z", "site-1", "1")], BuildMapping());

        result.Accepted.Should().ContainSingle();
    }

    [Fact]
    public void Validate_MappedColumnAbsentFromHeader_IsFileLevelSchemaValidationFailed()
    {
        var records = new[]
        {
            new RawRecord(1, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ts"] = "2026-03-15T10:00:00Z",
                ["sid"] = "site-1",
            }),
        };

        var result = Sut().Validate(records, BuildMapping());

        result.FileRejection.Should().NotBeNull();
        result.FileRejection!.ReasonCode.Should().Be(ReasonCodes.SchemaValidationFailed);
        result.FileRejection.Detail.Should().Contain("pwr_kw");
        result.Accepted.Should().BeEmpty();
        result.Rejected.Should().BeEmpty();
    }

    [Fact]
    public void Validate_PassThroughMode_SkipsHeaderCheck_AndStillEnforcesRequiredFields()
    {
        var mapping = BuildMapping();
        mapping.PassThroughUnmapped = true;
        var records = new[]
        {
            new RawRecord(1, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ts"] = "2026-03-15T10:00:00Z",
                ["sid"] = "",
                ["other"] = "x",
            }),
            new RawRecord(2, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ts"] = "2026-03-15T10:01:00Z",
                ["sid"] = "site-1",
                ["other"] = "x",
            }),
        };

        var result = Sut().Validate(records, mapping);

        result.FileRejection.Should().BeNull();
        result.Accepted.Select(r => r.RowIndex).Should().Equal(2);
        result.Rejected.Should().ContainSingle().Which.Why.ReasonCode.Should().Be(ReasonCodes.MissingRequiredField);
    }
}
