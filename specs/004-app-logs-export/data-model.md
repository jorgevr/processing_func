# Data Model: Application Logs Reach the Monitoring Backend

No persisted data and no new domain types. These are the telemetry shapes the feature guarantees (spec Key Entities).

## Message context (log scope)

Opened by `ProcessDatasetFunction` (outer) and again with `CorrelationId` by the command handler (inner), both already in the code.

| Key | Source | Present when |
| :--- | :--- | :--- |
| `CorrelationId` | Event `correlation_id`, or generated GUID fallback (a warning is logged) | After envelope validation |
| `EventId` | CloudEvent `id` | After envelope validation |
| `MessageId` | Service Bus message id | After envelope validation |

Lines logged before validation carry only what exists then (research D11 of spec 003); that is unchanged.

## Log record (exported)

| Field | Rule |
| :--- | :--- |
| Timestamp, severity, category, body/message template | As produced by `ILogger<T>` |
| Exception | Type, message, stack when the call passed an exception (FR-006) |
| Attributes `CorrelationId`, `EventId`, `MessageId` | From the active scope; only the current message's values (FR-002, SC-004) |
| Trace id / span id | From `Activity.Current` at log time; equals the producer's trace id for message handling (FR-003) |
| Resource `service.name` | `OTEL_SERVICE_NAME`, same as spans and metrics |

Validation rules: one exported record per log call (no duplicates); no record carries another message's identifiers; records outside a message
scope export without those attributes and without error.

## Trace record (span)

| Span | `correlation_id` tag |
| :--- | :--- |
| `dataset.process` (request) | Set explicitly by the handler (existing) |
| Every child span (`dataset.adls.read`, `dataset.csv.parse`, `dataset.validation.run`, `dataset.transform`, `dataset.silver.write`, `dataset.quarantine.write`, `dataset.quality.write`, `dataset.state.write`, `dataset.validated.publish`) | Copied from the parent at span start (FR-010) |

## State transitions

None. The exporter is enabled once at host start when the connection string is non-empty and stays enabled for the life of the host.

## Verification record

Section in `specs/003-silver-quarantine-quality/verification.md` (or a second record): run date, commit, queries used, correlation id and trace id,
`sent_at`, first-visible time per run, delta, verdict against 5 minutes.
