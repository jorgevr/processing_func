using System.Globalization;

namespace DatasetProcessingFunction.Application.Interfaces;

/// <summary>
/// A copy of an inbound message to enqueue again on the trigger queue (R3.10): the original body and application
/// properties (with <see cref="SourceBusyCounter.PropertyName"/> already incremented).
/// </summary>
public sealed record SourceBusyCopy(
    string Body,
    string? ContentType,
    string? Subject,
    string? CorrelationId,
    IReadOnlyDictionary<string, object> ApplicationProperties);

/// <summary>
/// Schedules a copy of a message whose source key is claimed by another event. The caller schedules first and
/// completes the original afterwards, so a failure here leaves the original uncompleted and it is retried.
/// </summary>
public interface ISourceBusyRescheduler
{
    Task ScheduleCopyAsync(SourceBusyCopy copy, TimeSpan delay, CancellationToken cancellationToken = default);
}

/// <summary>The outcome of reading the <c>source_busy_reschedules</c> counter of a message that hit <c>SourceBusy</c>.</summary>
/// <param name="Count">Reschedules already done; the limit itself when the stored value is unusable.</param>
/// <param name="Exhausted">The count has reached the limit: dead-letter, schedule nothing.</param>
/// <param name="CopyProperties">Every original property plus the counter set to <c>Count + 1</c>.</param>
public sealed record SourceBusyDecision(int Count, bool Exhausted, IReadOnlyDictionary<string, object> CopyProperties);

public static class SourceBusyCounter
{
    public const string PropertyName = "source_busy_reschedules";

    /// <summary>
    /// Absent counts as 0. A value that is not a non-negative whole number is treated as the limit, so a corrupt
    /// counter ends in dead-letter rather than rescheduling for ever.
    /// </summary>
    public static SourceBusyDecision Evaluate(IReadOnlyDictionary<string, object> properties, int maxReschedules)
    {
        ArgumentNullException.ThrowIfNull(properties);

        var count = properties.TryGetValue(PropertyName, out var raw) ? Read(raw, maxReschedules) : 0;
        var exhausted = count >= maxReschedules;

        var copy = new Dictionary<string, object>(properties.Count + 1);
        foreach (var (key, value) in properties)
            copy[key] = value;
        copy[PropertyName] = count + 1;

        return new SourceBusyDecision(count, exhausted, copy);
    }

    private static int Read(object? raw, int limit)
    {
        long value;
        switch (raw)
        {
            case int i: value = i; break;
            case long l: value = l; break;
            case short s: value = s; break;
            case byte b: value = b; break;
            case string text when long.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed):
                value = parsed;
                break;
            default: return limit;
        }

        return value < 0 ? limit : (int)Math.Min(value, int.MaxValue);
    }
}
