using DatasetProcessingFunction.Application.Events;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Application;

/// <summary>T064 (R3.9, R3.10): the outbound event id is a pure function of the inbound event id.</summary>
public sealed class EventIdFactoryTests
{
    private const string InboundA = "3f2a7c58-9b1e-4d0a-8f6c-2e5b1a7d9c04";
    private const string InboundB = "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99";

    [Fact]
    public void ForDatasetValidated_SameInboundId_GivesTheSameId()
    {
        EventIdFactory.ForDatasetValidated(InboundA).Should().Be(EventIdFactory.ForDatasetValidated(InboundA));
    }

    [Fact]
    public void ForDatasetValidated_DifferentInboundIds_Differ()
    {
        EventIdFactory.ForDatasetValidated(InboundA).Should().NotBe(EventIdFactory.ForDatasetValidated(InboundB));
    }

    [Fact]
    public void ForDatasetValidated_IsALowercaseCanonicalUuid_AndNotTheInboundId()
    {
        var id = EventIdFactory.ForDatasetValidated(InboundA.ToUpperInvariant());

        id.Should().MatchRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$");
        Guid.Parse(id).ToString("D").Should().Be(id);
        id.Should().NotBe(InboundA);
    }

    [Fact]
    public void ForDatasetValidated_IsANameBasedUuid_Version5()
    {
        EventIdFactory.ForDatasetValidated(InboundA)[14].Should().Be('5');
    }
}
