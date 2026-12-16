using DatasetProcessingFunction.Application.Commands;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Application;

/// <summary>T009: the outcome type <c>Published | QuarantinedFile | NoOp(cause)</c> (R3.3).</summary>
public sealed class ProcessDatasetResultTests
{
    private static readonly Uri Root = new("https://acct.blob.core.windows.net/silver/9068_ac_power/");

    [Fact]
    public void Published_CarriesCountRootAndOptionalQualityUri()
    {
        var published = new ProcessDatasetResult.Published(5, Root);

        published.RecordCount.Should().Be(5);
        published.SilverRoot.Should().Be(Root);
        published.QualityUri.Should().BeNull();
        published.Should().BeAssignableTo<ProcessDatasetResult>();
    }

    [Fact]
    public void Published_AllowsZeroRecords()
    {
        new ProcessDatasetResult.Published(0, Root).RecordCount.Should().Be(0);
    }

    [Fact]
    public void QuarantinedFile_CarriesReasonCode()
    {
        ProcessDatasetResult result = new ProcessDatasetResult.QuarantinedFile("EMPTY_DATASET");

        result.Should().BeOfType<ProcessDatasetResult.QuarantinedFile>()
            .Which.ReasonCode.Should().Be("EMPTY_DATASET");
    }

    [Theory]
    [InlineData(NoOpCause.DuplicateEvent)]
    [InlineData(NoOpCause.UnchangedContent)]
    [InlineData(NoOpCause.SupersededVersion)]
    public void NoOp_CarriesItsCause(NoOpCause cause)
    {
        ProcessDatasetResult result = new ProcessDatasetResult.NoOp(cause);

        result.Should().BeOfType<ProcessDatasetResult.NoOp>().Which.Cause.Should().Be(cause);
    }

    [Fact]
    public void Ok_IsTheTransitionalFactoryForPublished()
    {
        var result = ProcessDatasetResult.Ok(5, Root);

        result.Should().BeEquivalentTo(new ProcessDatasetResult.Published(5, Root));
    }

    [Fact]
    public void Outcomes_AreExhaustivelyMatchable()
    {
        static string Describe(ProcessDatasetResult r) => r switch
        {
            ProcessDatasetResult.Published => "published",
            ProcessDatasetResult.QuarantinedFile => "quarantined",
            ProcessDatasetResult.NoOp => "noop",
            _ => throw new InvalidOperationException("unknown outcome"),
        };

        Describe(new ProcessDatasetResult.Published(1, Root)).Should().Be("published");
        Describe(new ProcessDatasetResult.QuarantinedFile("X")).Should().Be("quarantined");
        Describe(new ProcessDatasetResult.NoOp(NoOpCause.DuplicateEvent)).Should().Be("noop");
    }
}
