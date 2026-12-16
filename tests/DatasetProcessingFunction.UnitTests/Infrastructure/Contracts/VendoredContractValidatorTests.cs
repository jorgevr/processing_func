using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Infrastructure.Contracts;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Infrastructure.Contracts;

/// <summary>T007: the generalised vendored-contract validator (R3.2, R3.9).</summary>
public sealed class VendoredContractValidatorTests
{
    private const string SchemaId = "urn:test:contracts:thing.v1.json";

    private const string Schema = """
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "$id": "urn:test:contracts:thing.v1.json",
          "type": "object",
          "required": ["name", "data"],
          "properties": {
            "name": { "type": "string", "minLength": 1 },
            "at": { "type": "string", "format": "date-time" },
            "data": {
              "type": "object",
              "required": ["count"],
              "properties": { "count": { "type": "integer", "minimum": 0 } }
            }
          },
          "additionalProperties": false
        }
        """;

    [Fact]
    public void Validate_ConformingDocument_IsValid()
    {
        var validator = new VendoredContractValidator("thing.v1.json", Schema);

        var result = validator.Validate("""{ "name": "a", "data": { "count": 3 } }""");

        result.IsValid.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public void Validate_ViolatingDocument_ReturnsErrors()
    {
        var validator = new VendoredContractValidator("thing.v1.json", Schema);

        var result = validator.Validate("""{ "name": "", "data": {} }""");

        result.IsValid.Should().BeFalse();
        result.Errors.Should().NotBeEmpty();
    }

    [Fact]
    public void Validate_MissingRequiredEnvelopeField_NamesIt()
    {
        var validator = new VendoredContractValidator("thing.v1.json", Schema);

        var result = validator.Validate("""{ "data": { "count": 1 } }""");

        result.IsValid.Should().BeFalse();
        string.Join(";", result.Errors).Should().Contain("name");
    }

    [Fact]
    public void Validate_UnknownEnvelopeField_IsRejected_ButUnknownDataFieldIsAccepted()
    {
        const string openData = """
            {
              "$id": "urn:test:contracts:open.v1.json",
              "type": "object",
              "properties": {
                "data": { "type": "object", "additionalProperties": true }
              },
              "additionalProperties": false
            }
            """;
        var validator = new VendoredContractValidator("open.v1.json", openData);

        validator.Validate("""{ "data": { "device_id": "d-1" } }""").IsValid.Should().BeTrue();
        validator.Validate("""{ "data": {}, "extra": 1 }""").IsValid.Should().BeFalse();
    }

    [Fact]
    public void Validate_FormatKeyword_IsAnnotationOnly_SoNoFormatPackageIsNeeded()
    {
        var validator = new VendoredContractValidator("thing.v1.json", Schema);

        var result = validator.Validate("""{ "name": "a", "at": "not-a-date", "data": { "count": 1 } }""");

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_MalformedJson_ThrowsJsonException()
    {
        var validator = new VendoredContractValidator("thing.v1.json", Schema);

        var act = () => validator.Validate("{ not json");

        act.Should().Throw<System.Text.Json.JsonException>();
    }

    [Fact]
    public void Constructor_NotAJsonSchema_FailsNamingTheSchema()
    {
        var act = () => new VendoredContractValidator("thing.v1.json", "{ this is not json !!!");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*thing.v1.json*")
            .WithMessage("*not a valid JSON Schema*");
    }

    [Fact]
    public void Constructor_EmptySchemaText_Fails()
    {
        var act = () => new VendoredContractValidator("thing.v1.json", "  ");

        act.Should().Throw<InvalidOperationException>().WithMessage("*thing.v1.json*");
    }

    [Fact]
    public void Constructor_SchemaWithoutId_Fails()
    {
        var act = () => new VendoredContractValidator("thing.v1.json", """{ "type": "object" }""");

        act.Should().Throw<InvalidOperationException>().WithMessage("*thing.v1.json*").WithMessage("*$id*");
    }

    [Fact]
    public void Constructor_WrongExpectedId_FailsNamingBothIds()
    {
        var act = () => new VendoredContractValidator(
            "thing.v1.json", Schema, expectedSchemaId: "urn:test:contracts:other.v1.json");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{SchemaId}*")
            .WithMessage("*urn:test:contracts:other.v1.json*");
    }

    [Fact]
    public void FromEmbeddedResource_Missing_FailsNamingTheResource()
    {
        var act = () => VendoredContractValidator.FromEmbeddedResource(
            typeof(VendoredContractValidator).Assembly, "does.not.exist.json");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*does.not.exist.json*")
            .WithMessage("*missing*");
    }

    [Fact]
    public void FromEmbeddedResource_RealVendoredSchema_LoadsAndValidates()
    {
        var validator = VendoredContractValidator.FromEmbeddedResource(
            typeof(VendoredContractValidator).Assembly,
            DatasetAvailableEventValidator.EmbeddedResourceName,
            DatasetAvailableEventValidator.ExpectedSchemaId);

        validator.SchemaId.Should().Be(DatasetAvailableEventValidator.ExpectedSchemaId);
        validator.Validate("{}").IsValid.Should().BeFalse();
    }

    [Fact]
    public void TwoInstancesOfTheSameSchema_CanCoexist()
    {
        var first = new VendoredContractValidator("thing.v1.json", Schema);
        var second = new VendoredContractValidator("thing.v1.json", Schema);

        first.Validate("""{ "name": "a", "data": { "count": 1 } }""").IsValid.Should().BeTrue();
        second.Validate("""{ "name": "a", "data": { "count": 1 } }""").IsValid.Should().BeTrue();
    }

    [Fact]
    public void ImplementsTheApplicationPort()
    {
        IContractValidator validator = new VendoredContractValidator("thing.v1.json", Schema);
        validator.SchemaId.Should().Be(SchemaId);
    }
}
