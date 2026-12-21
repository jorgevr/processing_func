using System.Diagnostics;
using DatasetProcessingFunction.Application.Tracing;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Application;

/// <summary>T047: TraceContext helper (R3.8).</summary>
public sealed class TraceContextTests
{
    private const string Property = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
    private const string Envelope = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";

    [Fact]
    public void Select_ApplicationPropertyWinsOverEnvelope() =>
        TraceContext.Select(Property, Envelope).Should().Be(Property);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    public void Select_EnvelopeIsTheFallback(string? property) =>
        TraceContext.Select(property, Envelope).Should().Be(Envelope);

    [Fact]
    public void Select_InvalidPropertyFallsBackToValidEnvelope() =>
        TraceContext.Select("00-00000000000000000000000000000000-b7ad6b7169203331-01", Envelope).Should().Be(Envelope);

    [Fact]
    public void Select_NothingValid_ReturnsNull() =>
        TraceContext.Select("nope", "also-nope").Should().BeNull();

    [Theory]
    [InlineData("not-a-traceparent")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("00-00000000000000000000000000000000-b7ad6b7169203331-01")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-0000000000000000-01")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331")]
    public void TryParse_RejectsInvalidOrAllZero(string? value) =>
        TraceContext.TryParse(value, out _).Should().BeFalse();

    [Fact]
    public void TryParse_AcceptsValidAndExposesTraceId()
    {
        TraceContext.TryParse(Property, out var ctx).Should().BeTrue();
        ctx.TraceId.ToHexString().Should().Be("0af7651916cd43dd8448eb211c80319c");
        ctx.SpanId.ToHexString().Should().Be("b7ad6b7169203331");
    }

    [Fact]
    public void FormatCurrent_WithoutActivity_ReturnsInbound()
    {
        Activity.Current = null;
        TraceContext.FormatCurrent(Envelope).Should().Be(Envelope);
    }

    [Fact]
    public void FormatCurrent_FormatsCurrentActivityAsW3C()
    {
        using var source = new ActivitySource("TraceContextTests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "TraceContextTests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = source.StartActivity("x")!;
        var formatted = TraceContext.FormatCurrent(Envelope);

        formatted.Should().Be($"00-{activity.TraceId.ToHexString()}-{activity.SpanId.ToHexString()}-{(byte)activity.ActivityTraceFlags:x2}");
        formatted.Should().MatchRegex("^00-[0-9a-f]{32}-[0-9a-f]{16}-[0-9a-f]{2}$");
    }
}
