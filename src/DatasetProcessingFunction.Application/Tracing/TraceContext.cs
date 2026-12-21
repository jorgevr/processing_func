using System.Diagnostics;

namespace DatasetProcessingFunction.Application.Tracing;

/// <summary>
/// W3C trace-context helpers for R3.8: choose the inbound <c>traceparent</c> (broker application property first,
/// envelope as fallback), parse it into a parent <see cref="ActivityContext"/>, and format the current activity
/// for records that must belong to the processing trace.
/// </summary>
public static class TraceContext
{
    private const string AllZeroTraceId = "00000000000000000000000000000000";
    private const string AllZeroSpanId = "0000000000000000";

    /// <summary>Parses a W3C <c>traceparent</c>; rejects malformed values and all-zero trace or span ids.</summary>
    public static bool TryParse(string? traceparent, out ActivityContext context)
    {
        context = default;
        if (string.IsNullOrWhiteSpace(traceparent)
            || !ActivityContext.TryParse(traceparent, null, out var parsed))
            return false;

        if (parsed.TraceId.ToHexString() == AllZeroTraceId || parsed.SpanId.ToHexString() == AllZeroSpanId)
            return false;

        context = parsed;
        return true;
    }

    /// <summary>
    /// The first valid candidate, in order: the application property wins, the envelope value is the fallback.
    /// Returns null when neither is a valid <c>traceparent</c>.
    /// </summary>
    public static string? Select(string? applicationProperty, string? envelope)
    {
        if (TryParse(applicationProperty, out _)) return applicationProperty;
        if (TryParse(envelope, out _)) return envelope;
        return null;
    }

    /// <summary>
    /// The current activity as <c>00-{trace}-{span}-{flags}</c>, or <paramref name="inbound"/> when no activity is
    /// recording (no listener sampled it).
    /// </summary>
    public static string FormatCurrent(string inbound)
    {
        var activity = Activity.Current;
        if (activity is null || activity.TraceId.ToHexString() == AllZeroTraceId)
            return inbound;

        return $"00-{activity.TraceId.ToHexString()}-{activity.SpanId.ToHexString()}-{(byte)activity.ActivityTraceFlags:x2}";
    }
}
