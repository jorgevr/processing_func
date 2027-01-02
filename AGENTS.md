# AGENTS.md — processing-func

## 1. Purpose

Azure Functions (.NET 10 isolated worker) that consumes `solar.pvdaq.dataset.available` CloudEvents off Service Bus queue `raw-energy-events`, reads the source CSV from ADLS Gen2, validates/transforms it into the canonical schema, and writes Parquet to the `bronze` filesystem.
Publishes `dataset.validated` (a CloudEvent, validated against the vendored contract) to the `dataset-validated` queue on success, last after every write. Whole-file defects go to quarantine and complete the message; deterministic defects and unknown failures are routed by outcome (§4).

## 2. Structure

- `src/DatasetProcessingFunction/` — Functions host: `Program.cs` DI wiring + OTel bootstrap, `ProcessDatasetFunction` (Service Bus trigger), `WarmupFunction`.
- `src/DatasetProcessingFunction.Application/` — MediatR commands/notifications, port interfaces (`IDatasetReader`, `ISilverWriter`, `IQuarantineWriter`, `IQualityRecordWriter`, `IProcessingStateStore`, `IDatasetValidatedPublisher`, `ISourceBusyRescheduler`, `IProcessingMetricsEmitter`, `ISchemaRegistry`).
- `src/DatasetProcessingFunction.Domain/` — value objects, aggregates, domain services (CSV parsing, schema transform, validation, enrichment); no Azure SDK dependency.
- `src/DatasetProcessingFunction.Infrastructure/` — ADLS/OneLake, Service Bus, Schema Registry adapters implementing the Application ports. Silver is written by data date; quarantine, quality records (`silver/_quality/`) and processing state (`silver/_state/`) are plain JSON/CSV blobs, no Table Storage or database.
- `tests/DatasetProcessingFunction.UnitTests/` — in-memory fakes, no Azure dependency.
- `tests/DatasetProcessingFunction.IntegrationTests/` — mocked infrastructure, no Docker needed.
- `infrastructure/` — Bicep modules + `azure.yaml` (AZD).
- `schemas/` — vendor schema registry JSON (shared contract — see §5).
- `scripts/` — local dev helpers (`seed-azurite.js`, `send-test-message`).

## 3. Commands

Verified working from the repo root on 2026-09-24:

| Purpose | Command |
| --- | --- |
| Setup (restore) | `dotnet restore DatasetProcessingFunction.slnx` |
| Build | `dotnet build DatasetProcessingFunction.slnx` |
| Lint/format check | `dotnet format DatasetProcessingFunction.slnx --verify-no-changes` |
| Unit tests | `dotnet test tests/DatasetProcessingFunction.UnitTests/` |
| Integration tests | `dotnet test tests/DatasetProcessingFunction.IntegrationTests/` (mocked infra, no Docker) |

**Needs the Docker emulator stack** (root `docker-compose.yml`: Azurite + Service Bus emulator) — don't start it, just note the dependency:
- Run locally: copy `local.settings.json.template` → `local.settings.json` with emulator values, then `cd src/DatasetProcessingFunction && func start`.

`dotnet format DatasetProcessingFunction.slnx --verify-no-changes` passes (verified 2026-09-28).

## 4. Conventions

- **Layering**: Domain has no Azure SDK references; Infrastructure implements the ports declared in Application. `Program.cs`/Functions only wire DI and glue triggers to MediatR — business logic lives in command handlers, not the Function class.
- **DI**: expensive clients (`ServiceBusClient`, `BlobServiceClient`) are Singletons in `Program.cs` (ADR 0005 — Blob API everywhere, no `DataLakeServiceClient`). Two separate `BlobServiceClient`s exist, one per storage account (docs/contracts.md "Shared configuration"): a keyed one (`DataStorageKeys.DataStorage`) for dataset reads and Bronze writes, and an unkeyed one for the schema registry — never mix them up. Dual-mode auth: connection-string/SAS for the local emulator (`UseDevelopmentEmulator`/`UseDevelopmentStorage`), otherwise `DefaultAzureCredential`.
- **Failure routing is outcome-based**: the handler returns `Published`, `QuarantinedFile` or `NoOp(cause)` and the function completes the message for every one of them; failures are exceptions. A deterministic defect (`InvariantViolation`, `QuarantineRecordInvalid`, `QualityRecordInvalid`, `OutboundEventInvalid`) is dead-lettered at once with its own reason and counted in `dead_letters_by_reason` (never retried); `SourceBusy` completes the original and schedules a copy (`source_busy_reschedules`), dead-lettering `SourceBusyExhausted` at the limit.
- **Processing state lives under `silver/_state`** (Blob API, ETag-conditional writes; ADR 0005): an event marker per processed CloudEvent id and one pointer per source key, with an expiring claim taken before the first write. No Table Storage. Contracts for `reason.json`, the quality record and the outbound event are vendored schemas; every record is validated in a `Prepare` step before the first write.
- **Error handling**: `ProcessDatasetFunction` dead-letters envelope/contract problems, `UnknownSchemaException` and a 404 `RequestFailedException` with a distinct reason code + JSON detail (empty, header-only, UTF-16 and unparseable files are quarantined and completed instead, not dead-lettered). Any other exception is rethrown so Service Bus retries delivery — never swallow an unrecognized exception.
- **Retries**: Azure SDK retry is disabled (`BlobClientOptions.Retry.MaxRetries = 0`); a Polly v8 `ResiliencePipeline` per dependency (`adls-read`, `schema-registry-read`) owns retry (2 attempts, exponential backoff + jitter). 404 (unknown schema) is excluded — it's not transient.
- **Logging/OTel**: exporter-only OpenTelemetry path (`AddOpenTelemetry().WithTracing/WithMetrics().UseFunctionsWorkerDefaults()`) — never add the Azure Monitor AspNetCore distro (duplicate spans). Azure Monitor exporter wires only when `APPLICATIONINSIGHTS_CONNECTION_STRING` is set; the default App Insights `Warning+` `ILogger` filter rule is removed so all log levels flow through. Traces, metrics **and logs** each get an Azure Monitor exporter under that same connection-string guard (`Telemetry/TelemetryRegistration.cs`, spec 004); `CorrelationIdSpanProcessor` copies `correlation_id` from the request span to every child span. Telemetry tests build the production wiring with `TelemetryTestHost` and must filter spans by trace id (the `ActivitySource` is process-global).
- **Idempotency**: Service Bus binding uses `autoComplete: false` (host.json); the function always ends in an explicit `CompleteMessageAsync` or `DeadLetterMessageAsync` — never a silent return. `CorrelationId` comes from the event, or a generated `Guid` fallback that's logged as a warning.

## 5. Boundaries

- Edit only this repo (`services/processing-func`); don't touch other submodules or the workspace root except as directed.
- `schemas/`, the CloudEvents/message envelope shapes, root `docker-compose.yml` and `.env.example` are shared contracts owned by the Contract Owner role (workspace-root `AGENTS.md` §3) — don't change them here.
- Never commit `local.settings.json`, `.env`, or Azurite runtime data (`azurite-data/`, `__azurite_db_*`, `__blobstorage__/`, `__queuestorage__/`, `AzuriteConfig`).
- Specs live in `specs/NNN-*/` in this repo (spec-kit), not at the workspace root.

## 6. Skills

- `az-cost-optimize` — analyze this repo's `infrastructure/` Bicep (and/or deployed resources) for cost savings; opens GitHub issues per finding.
- `dockerfile` — generate/update this service's `Dockerfile` and its `docker-compose.yml` fragment, keeping local-dev parity with the Azure Container Apps target.
