namespace DatasetProcessingFunction.UnitTests.Fakes;

/// <summary>A <see cref="TimeProvider"/> whose clock only moves when a test says so.</summary>
internal sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
