using DatasetProcessingFunction.Domain.ValueObjects;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Domain;

public sealed class ReasonCodesTests
{
    [Theory]
    [InlineData("RequiredField", "MISSING_REQUIRED_FIELD")]
    [InlineData("NumericParse", "TYPE_MISMATCH")]
    [InlineData("NumericRange", "VALUE_OUT_OF_RANGE")]
    [InlineData(ReasonCodes.TimestampParseRule, "TIMESTAMP_UNPARSEABLE")]
    public void FromRule_MapsValidatorRuleToCode(string rule, string expected) =>
        ReasonCodes.FromRule(rule).Should().Be(expected);

    [Fact]
    public void FromRule_UnknownRule_FallsBackToSchemaValidationFailed() =>
        ReasonCodes.FromRule("SomethingNew").Should().Be("SCHEMA_VALIDATION_FAILED");

    [Fact]
    public void EveryKnownCode_MatchesContractPattern()
    {
        var codes = typeof(ReasonCodes).GetFields()
            .Where(f => f.IsLiteral && f.Name != nameof(ReasonCodes.Pattern) && f.Name != nameof(ReasonCodes.TimestampParseRule))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        codes.Should().NotBeEmpty().And.OnlyContain(c => ReasonCodes.IsWellFormed(c));
    }

    [Theory]
    [InlineData("UNMAPPED_SCHEMA")]
    [InlineData("BRAND_NEW_CODE_2")]
    public void UnknownNewCode_IsAcceptedByShape(string code) => ReasonCodes.IsWellFormed(code).Should().BeTrue();

    [Theory]
    [InlineData("lower_case")]
    [InlineData("AB")]
    [InlineData("1ABC")]
    [InlineData("")]
    [InlineData(null)]
    public void BadShape_IsRejected(string? code) => ReasonCodes.IsWellFormed(code).Should().BeFalse();
}
