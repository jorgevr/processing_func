using DatasetProcessingFunction.Application.Interfaces;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Application;

/// <summary>
/// T101 (R3.10, R3.8): the <c>source_busy_reschedules</c> counter rides on the copy. Each copy carries the previous
/// value plus one; anything that is not a non-negative whole number counts as the limit; no other property is lost.
/// </summary>
public sealed class SourceBusyCounterTests
{
    private const int Max = 10;

    private static Dictionary<string, object> Props(object? counter = null)
    {
        var props = new Dictionary<string, object>
        {
            ["traceparent"] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
            ["correlation_id"] = "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99",
        };
        if (counter is not null) props[SourceBusyCounter.PropertyName] = counter;
        return props;
    }

    [Fact]
    public void ThreeConsecutiveSourceBusyOutcomes_CarryPreviousValuePlusOne_AndKeepEveryOtherProperty()
    {
        var props = Props();
        var seen = new List<object>();
        for (var i = 0; i < 3; i++)
        {
            var decision = SourceBusyCounter.Evaluate(props, Max);
            decision.Exhausted.Should().BeFalse();
            decision.CopyProperties.Should().ContainKey("traceparent").And.ContainKey("correlation_id");
            decision.CopyProperties["traceparent"].Should().Be(props["traceparent"]);
            decision.CopyProperties["correlation_id"].Should().Be(props["correlation_id"]);
            seen.Add(decision.CopyProperties[SourceBusyCounter.PropertyName]);
            props = new Dictionary<string, object>(decision.CopyProperties);
        }

        seen.Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Evaluate_DoesNotMutateTheOriginalProperties()
    {
        var props = Props(2);
        SourceBusyCounter.Evaluate(props, Max);
        props[SourceBusyCounter.PropertyName].Should().Be(2);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(11, true)]
    public void TheLimitIsTheBoundary(int count, bool exhausted)
    {
        var decision = SourceBusyCounter.Evaluate(Props(count), Max);
        decision.Exhausted.Should().Be(exhausted);
        decision.Count.Should().Be(count);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData(-1)]
    [InlineData(-5L)]
    [InlineData(1.5)]
    public void ANonNumericOrNegativeValue_IsTreatedAsTheLimit(object value)
    {
        var decision = SourceBusyCounter.Evaluate(Props(value), Max);
        decision.Exhausted.Should().BeTrue();
        decision.Count.Should().Be(Max);
    }

    [Theory]
    [InlineData(3L)]
    [InlineData((short)3)]
    [InlineData("3")]
    public void WholeNumbersOfAnyIntegerShape_AreRead(object value)
    {
        var decision = SourceBusyCounter.Evaluate(Props(value), Max);
        decision.Count.Should().Be(3);
        decision.CopyProperties[SourceBusyCounter.PropertyName].Should().Be(4);
    }
}
