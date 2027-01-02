# Telemetry Attribute Contract

Internal contract between the service and whoever queries the monitoring backend. Not a vendored schema; the shared contracts in `schemas/` and the
CloudEvents shapes are not touched by this feature.

## Identifiers

| Name | Where | Meaning |
| :--- | :--- | :--- |
| `CorrelationId` | Log record attribute (from scope) | Event `correlation_id` or the generated fallback |
| `EventId` | Log record attribute (from scope) | CloudEvent id |
| `MessageId` | Log record attribute (from scope) | Service Bus message id |
| `correlation_id` | Span tag (request span and every child span) | Same value as `CorrelationId` for that message |
| `operation_Id` (backend field) | Request, dependency and trace rows | The producer's W3C trace id (32 hex) |

Naming is deliberately unchanged: log attributes keep the PascalCase scope keys used since spec 003, span tags keep `correlation_id`. Queries must
use the right one per table.

## Guarantees

1. With `APPLICATIONINSIGHTS_CONNECTION_STRING` set, every log line written while a message is handled is exported with `CorrelationId`, `EventId`,
   `MessageId` of that message and the message's trace id, and is queryable within 5 minutes.
2. With it empty or unset, no exporter is registered and nothing is attempted.
3. Export problems never change the message outcome (complete, dead-letter, retry).
4. Every span for a message carries `correlation_id`.

## Reference queries (Application Insights Logs)

```kusto
// everything for one trace
union requests, traces, dependencies
| where operation_Id == "<32 hex trace id>"
| order by timestamp asc

// log lines by correlation id
traces
| where tostring(customDimensions.CorrelationId) == "<correlation id>"
| project timestamp, severityLevel, message, operation_Id, ingestion = ingestion_time()
| order by timestamp asc

// spans by correlation id
union requests, dependencies
| where tostring(customDimensions.correlation_id) == "<correlation id>"
```

The exact `customDimensions` key names are confirmed by the final verification run (research R4.3) and corrected here if they differ.
