# Research: Application Logs Reach the Monitoring Backend

No `NEEDS CLARIFICATION` remained after the spec. The items below are the technical unknowns settled before design. Items marked
**verify in task** are decided here but must be confirmed by the first failing/passing test, because they depend on library behaviour
that was read from package XML docs, not run.

## R4.1 How to register the log exporter

- **Decision**: register it on the existing `AddOpenTelemetry()` builder with `.WithLogging(l => l.AddAzureMonitorLogExporter(...))`, inside the
  same connection-string guard as traces and metrics.
- **Rationale**: both `OpenTelemetryBuilder.WithLogging(Action<LoggerProviderBuilder>)` (OpenTelemetry.Extensions.Hosting 1.19.1) and
  `AddAzureMonitorLogExporter(LoggerProviderBuilder, ...)` (Exporter 1.9.0) exist in the referenced packages. This keeps all three signals in one
  place, shares one resource (`OTEL_SERVICE_NAME`), and is what the T093 finding proposed.
- **Alternatives**: `builder.Logging.AddOpenTelemetry(o => o.AddAzureMonitorLogExporter(...))` (the `OpenTelemetryLoggerOptions` overload also
  exists). Works, but splits the OTel setup across two APIs and resource configuration can differ between them. Kept as fallback if the
  duplicate-record check below fails.

## R4.2 Keep `Logging.AddOpenTelemetry(IncludeScopes = true)` and avoid duplicates (verify in task)

- **Decision**: keep `IncludeScopes = true` (the constitution requires it, and scopes are how `CorrelationId`, `EventId`, `MessageId` reach records).
  `WithLogging()` also registers the OpenTelemetry logger provider; the test asserts exactly one exported record per log call.
- **Rationale**: if both registrations produced two providers, every line would be exported twice. The duplicate test is a hard gate; if it fails,
  drop the standalone `Logging.AddOpenTelemetry` call and set `IncludeScopes` through `Configure<OpenTelemetryLoggerOptions>` instead.
- **Alternatives**: none worth keeping; duplicates are a bug, not a trade-off.

## R4.3 Scopes become attributes

- **Decision**: rely on `IncludeScopes = true` so the scope dictionary entries `CorrelationId`, `EventId`, `MessageId` are exported as log record
  attributes (Application Insights shows them as custom properties on the `traces` row).
- **Rationale**: this is the documented behaviour of the OpenTelemetry logger provider and what spec 003 R3.8 (research A6) assumed.
- **Verify in task**: the in-memory test reads `LogRecord.ForEachScope` / attributes; the real Application Insights run (final task) confirms the
  property names in the `traces` table (`customDimensions`).
- **Note**: the handler opens its own `CorrelationId` scope with the same value inside the Function's scope. The record then has the key from both
  scopes; the contract says duplicate keys with equal values are acceptable. Do not remove either scope in this feature.

## R4.4 Correlation id on every span

- **Decision**: a `BaseProcessor<Activity>` (`CorrelationIdSpanProcessor`) registered on the tracing pipeline. `OnStart` copies the `correlation_id` tag
  from the parent activity if the child has none. The root `dataset.process` span keeps setting the tag explicitly (unchanged).
- **Rationale**: ten `StartActivity` call sites in the handler would each need a tag line otherwise; a processor is one place, cannot be forgotten
  for a future span, and keeps the handler free of telemetry plumbing. Parent lookup is cheap (`Activity.Parent`).
- **Alternatives**: (a) set the tag at every call site: more churn, easy to miss; (b) OTel baggage: baggage is not added to span tags automatically
  and would leak into outbound propagation headers; (c) leave child spans tied by trace id only: rejected in the spec (FR-010).
- **Edge**: spans started with no `dataset.process` ancestor (e.g. warm-up) get no tag; that is correct.

## R4.5 Flush on shutdown and failure isolation

- **Decision**: no custom code. The OpenTelemetry hosting integration disposes the logger provider with the host, which flushes the batch
  processor. The Azure Monitor exporter swallows and retries network failures internally and never throws into `ILogger.Log`.
- **Rationale**: FR-008/FR-009 are properties of the library; the plan tests only what this repo controls (registration guard, no throw when the
  connection string is invalid or the endpoint is unreachable).
- **Verify in task**: unit-level test builds the host with a syntactically valid connection string pointing at an unroutable endpoint, logs a line and
  disposes the host; it must neither throw nor hang past a short timeout.

## R4.6 Log levels

- **Decision**: no change to `host.json` `logging.logLevel` (`Default` Information, `DatasetProcessingFunction` Debug) and no change to the existing
  App Insights `Warning+` rule removal. FR-005 is read as "no filter between the service's own logging config and the backend".
- **Rationale**: with `telemetryMode: OpenTelemetry` the `logging.applicationInsights` section is ignored; `logLevel` is the only filter.

## R4.7 Sensitive data

- **Decision**: no new data is logged. Export reuses what is already written to the console. A short review of current log statements is part of the
  final task (grep for connection strings, SAS tokens, file contents in `Log*` calls) before enabling export in a shared environment.
- **Rationale**: FR-011. Exporting widens the audience (anyone with access to Application Insights), not the content.

## R4.8 Measuring send-to-visible (SC-008, FR-004)

- **Decision**: reuse the T093 sender and Application Insights query; record `sent_at` (sender console) and the earliest `timestamp` / ingestion time
  of the `traces` row. Take at least 3 runs. Query: `union requests, traces, dependencies | where operation_Id == "<trace id>"` plus
  `traces | where customDimensions.CorrelationId == "<id>"`; compare `ingestion_time()`.
- **Rationale**: matches the evidence recorded in `verification.md`, so the new record is comparable.
- **Cleanup**: throwaway Application Insights resource, connection string only in the gitignored `local.settings.json`, resource group deleted after.

## R4.9 Outcome-and-reason log lines per path (T032, SC-007)

Audit of `ProcessDatasetFunction.cs` and `ProcessDatasetCommandHandler.cs` on 2026-12-31. All lines run inside the message scope, so they carry the
correlation id once the envelope has validated.

| Path | Log line (level) | States outcome and reason? |
| :--- | :--- | :--- |
| `Published` | "Dataset {DatasetId} processed. {Count} records" (Information) | Yes |
| `QuarantinedFile` | Handler: "...unusable as a whole — quarantining as {ReasonCode}" (Warning); function: "Dataset {DatasetId} quarantined as {ReasonCode}" (Warning) | Yes |
| `NoOp` (duplicate event, unchanged content, superseded) | Handler: "Event {EventId} was already processed — no-op", "...is a no-op: {Cause}", "...superseded" (Information/Warning); function: "Dataset {DatasetId} was a no-op: {Cause}" | Yes |
| `UnrecognizedEventType` | "Unrecognized event type {ActualType}... — dead-lettering" (Warning) | Yes |
| `EnvelopeValidationFailed` | "Envelope validation failed for message {MessageId}: {Errors}" (Warning) | Reason yes; outcome (dead-letter) implicit |
| `DeserializationFailed` | "Failed to deserialize message {MessageId}" + exception (Error) | Reason yes; outcome implicit |
| `InvalidStoragePath` | "Invalid storage_path URI in message {MessageId}: {Path}" (Error) | Reason yes; outcome implicit |
| `InvariantViolation`, `QuarantineRecordInvalid`, `QualityRecordInvalid`, `OutboundEventInvalid` | "Deterministic defect {Reason} processing dataset... — dead-lettering" (Error) | Yes |
| `UnknownSchema` | "Unknown schema for vendor... — dead-lettering" (Warning) | Yes |
| `SourceFileNotFound` | "Source file not found for dataset..." (Warning) | Reason yes; outcome implicit |
| `ServiceBusPublishFailed` | "Non-transient Service Bus failure ({Reason})... — dead-lettering" (Warning) | Yes |
| `SourceBusy` reschedule | "Source of dataset... is busy — rescheduling in {DelaySeconds} s" (Warning) | Yes |
| `SourceBusyExhausted` | "...still busy after {Count} reschedules — dead-lettering" (Error) | Yes |
| Unrecognized exception | "Unhandled exception processing dataset..." + exception (Error) | Yes (retried by the broker) |

**Result: nothing is missing.** Every path logs the reason it ended that way. Four dead-letter lines (`EnvelopeValidationFailed`,
`DeserializationFailed`, `InvalidStoragePath`, `SourceFileNotFound`) name the reason but do not say "dead-lettering"; the spec assumption only allows adding a
line where one is *missing*, so no log content is changed (T033 closed with no code change). The reason code itself is also on the dead-lettered message.

## R4.7a Sensitive-data review result (T025, 2026-12-31)

Every `Log*` call under `src/` was read. None interpolates a connection string, key, SAS token, file content or row value. Logged identifiers: dataset id,
event id, message id, vendor/schema version, reason codes, counts, and blob or `storage_path` URIs. In production the clients use `DefaultAzureCredential`, so
blob URIs carry no SAS; the local emulator uses shared-key development storage. Envelope validation errors (`Envelope validation failed ... {Errors}`) come
from the JSON-schema validator and can echo a rejected field's path and, for pattern failures, its message; this is already written to the console today (FR-011
is "no more than the console"), so it is left unchanged and noted for the owner. Exception logs carry exception text as before. Nothing changed.
