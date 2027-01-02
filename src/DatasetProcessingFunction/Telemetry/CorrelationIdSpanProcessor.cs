using System.Diagnostics;
using OpenTelemetry;

namespace DatasetProcessingFunction.Telemetry;

/// <summary>
/// Spec 004 FR-010: the handler sets <c>correlation_id</c> on the request span only; this copies it from the parent onto
/// every child span as it starts, so each span is tied to its message without a join through the trace id.
/// A span that already carries the tag keeps its own value; a span with no tagged parent gets none.
/// </summary>
public sealed class CorrelationIdSpanProcessor : BaseProcessor<Activity>
{
    public const string TagName = "correlation_id";

    public override void OnStart(Activity data)
    {
        if (data.GetTagItem(TagName) is not null)
            return;

        if (data.Parent?.GetTagItem(TagName) is string { Length: > 0 } correlationId)
            data.SetTag(TagName, correlationId);
    }
}
