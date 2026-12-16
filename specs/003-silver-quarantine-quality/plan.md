# Implementation Plan: Silver by Data Date, Quarantine, Idempotent Processing and Quality Record

**Branch**: `003-silver-quarantine-quality` | **Date**: 2026-12-16 | **Spec**: [spec.md](spec.md)
**Input**: Feature specification from `/specs/003-silver-quarantine-quality/spec.md`

## Summary

Bring `processing-func` from "one file, one silver blob per processing day, any bad row fails the file" to the Layer 2
target: silver partitioned by data date and keyed per source file (R3.5), a real quarantine layer (R3.2) fed by corrected
failure routing (R3.3) and row-level rejection (R3.4), linked traces (R3.8), a contract-valid `dataset-validated`
CloudEvent that points at a quality record (R3.9), and idempotent consumption on the event id plus a hash no-op against
the latest version of a source (R3.10). The quality record (brief FR-11/brief FR-11a) is filed under R3.9.

Technical approach, in one paragraph: keep the existing four-project layout and MediatR handler, but turn the handler from
"throw on any problem" into an outcome-returning pipeline with a fixed write order (research D14). Domain gains pure
services (row partitioning with duplicate handling, data-date partitioner, quality assessor). Application gains ports for
quarantine, quality, state and the typed outbound event. Infrastructure implements them on the Blob API only, using small
JSON objects under `silver/_quality/` and `silver/_state/` and no new package or infrastructure (research D2, D3). Out of
scope: gap detection (spec 004), R3.1/R3.6/R3.7 (Done).

## Technical Context

**Language/Version**: .NET 10 (LTS), Azure Functions v4 isolated worker (existing)
**Primary Dependencies** (all already referenced; **no new package**): MediatR 15.x, CsvHelper 33.x, Parquet.Net 4.23.5,
Azure.Storage.Blobs 12.29.x, Azure.Messaging.ServiceBus 7.21.x, JsonSchema.Net 9.4.0 (vendored-contract validation),
Microsoft.Extensions.Resilience (Polly v8), OpenTelemetry 1.19.x / Azure Monitor exporter 1.9.0
**Storage**: Blob API only (ADR 0005). Containers `bronze` (read), `silver`, `quarantine`; the schema registry stays on its
separate account. Control-plane state as blob objects under `silver/_state/` (research D3). Azurite locally.
**Testing**: xUnit (+ Moq where already used); unit tests with in-memory fakes, integration tests with mocked
infrastructure (no Docker), per AGENTS.md. Tests are written first (constitution VII).
**Target Platform**: Azure Functions on the existing Premium/Container Apps target; local via Azurite + Service Bus emulator
**Project Type**: Event-driven function app, four source projects plus two test projects (unchanged)
**Performance Goals**: not specified; brief NFR-5 defers to measured file sizes. The file is buffered once in memory, as the
parser already does. No tuning in this plan.
**Constraints**: Service Bus Basic tier, queues only; `autoComplete: false`; Azure SDK retry stays off and Polly owns retry
(`adls-read`); a new pipeline is needed for state and quarantine writes (Foundational task T010); no secrets in config; Managed
Identity in cloud, connection string locally (existing dual mode)
**Scale/Scope**: one function, 16 concurrent handlers; per-source ordering handled by the state pointer with a claim and conditional writes (research D4)
**OpenTelemetry Exporter**: Azure Monitor (`Azure.Monitor.OpenTelemetry.Exporter`), optional OTLP; exporter-only path stays
**CI/CD Platform**: GitHub Actions (existing workflows); gates build, format, unit, integration

## Constitution Check

Both files read: `.specify/memory/platform-constitution.md` (binding, wins on conflict) and
`.specify/memory/constitution.md` v2.0.0 DRAFT. Result: **PASS** with one flagged item and two follow-ups; no
Complexity Tracking entry is needed.

### Platform constitution

| Principle | How this plan satisfies it | R |
| :--- | :--- | :--- |
| 3 Silver is the operational truth | Silver holds only validated rows; quality alongside; Layer 3 reads `{dataset_id}/*/*.parquet` | R3.5 |
| 4 DLQ for messages, quarantine for data | The function dead-letters only message-level faults; data faults become outcomes (research D15) | R3.3 |
| 5 No silent drops | Reconciliation invariant enforced before any write; blank cell is null, never coerced (D7) | R3.4 |
| 6 Deterministic facts, no ML | Quality assessor is pure and offline (FR-042) | R3.9 |
| 8 Idempotent everywhere | event marker, hash/version pointer, deterministic bytes (D3, D4, D6) | R3.10, R3.5 |
| 9 Contracts explicit, versioned | Inbound/outbound/quarantine validated against vendored copies; no contract edited here | R3.2, R3.9 |
| 10 Traceable end to end | real inbound `traceparent` parents the span, copied to records and event (D11, D12) | R3.8 |
| 12, 13 Managed identity, local parity | existing dual-mode clients reused; everything on Blob API | all |
| §7 "no target without a migration task" | every item maps to an R-number; state store and quality record come from the Layer 2 brief itself (brief FR-11, brief FR-13, section 8) | R3.9, R3.10 |

### Service constitution (v2.0.0 draft)

| Principle | Status |
| :--- | :--- |
| I Event-driven, DLQ vs quarantine | PASS: matches R3.3; outbound is a typed, versioned event |
| II DDD | PASS: new value objects and services live in Domain with no Azure types. The existing `DatasetProcessingJob` aggregate is adapted, not retired: it owns the row-count invariant (source rows = silver + quarantine + identical duplicates) and its status transitions (tasks T086–T087) |
| III CQRS (non-negotiable) | PASS: the handler is a command returning a typed outcome; reads (state lookup) are internal to the command, no query handler mutates. **Flag**: the state lookup inside a command handler is a judgement call under "no handler both mutates and returns business data"; it returns an outcome, not business data. Raise in review if the owner reads it differently. |
| IV IaC | PASS, with follow-up: new queue and container expectations are reported to the Contract Owner/R4, not changed here (research "Open items") |
| V Observability | PASS: metrics and spans extended; `telemetryMode: OpenTelemetry` already in `host.json`. Finding A6 (log scopes) is a task, not an assumption |
| VI Security | PASS: no new secret; same credential modes; no keys in code |
| VII Test-first | PASS: every workstream starts with failing tests; the ≥ 80% Domain+Application coverage gate applies to the new code |
| VIII Isolated worker, idempotency | PASS: `autoComplete:false` kept, explicit complete/dead-letter, no swallowed exceptions, silver by data date. "Deterministic failures are never retried": a reconciliation mismatch and a contract-invalid `reason.json`, quality record or outbound event are found in the `Prepare` step before the first write and dead-lettered at once as `InvariantViolation`, `QuarantineRecordInvalid`, `QualityRecordInvalid` and `OutboundEventInvalid` (research D14, D15); only genuinely unknown and transient failures are retried |
| IX OpenTelemetry | PASS: spans `dataset.silver.write`, `dataset.quarantine.write`, `dataset.quality.write`; Meter metrics; no console exporter, no AspNetCore distro |
| Technology table | PASS: no deviation (no new tech) |

Re-check after design (Phase 1): unchanged, no violations introduced. The constitution's `tests/Unit` / `tests/Integration`
path wording differs from the real project names; that is pre-existing and not a feature violation.

### OTel and CI gates from the template

- [x] `host.json` has `"telemetryMode": "OpenTelemetry"`
- [x] `Microsoft.Azure.Functions.Worker.OpenTelemetry` already referenced
- [ ] `OTEL_SERVICE_NAME` is in the local template; the Bicep parameter is R4 (root), flagged
- [x] `.UseFunctionsWorkerDefaults()` plus Azure Monitor exporter in `Program.cs`; no console exporter, no
  `AddApplicationInsightsTelemetryWorkerService`
- [ ] `builder.Logging.AddOpenTelemetry(... IncludeScopes = true)` not present (finding A6): task under R3.8
- CI/CD gates (OIDC, slot swap, `AzureFunctionApp@2`, what-if) are existing pipeline concerns; this feature changes no
  pipeline or infrastructure file.

## Project Structure

### Documentation (this feature)

```text
specs/003-silver-quarantine-quality/
├── plan.md                                  # this file
├── research.md                              # Phase 0
├── data-model.md                            # Phase 1
├── quickstart.md                            # Phase 1
├── contracts/
│   ├── storage-layout.md                    # at-rest layout, proposed
│   ├── quality-record.v1.schema.json        # proposed at-rest schema
│   └── ports.md                             # port seams + handler behaviour table
├── checklists/requirements.md
└── tasks.md                                 # Phase 2 (/speckit.tasks), not created here
```

### Source code (existing four-project layout, extended)

```text
src/
├── DatasetProcessingFunction/                       # glue only
│   ├── Functions/ProcessDatasetFunction.cs          # widen inbound model; trace/correlation scope; outcome→complete; drop data catch blocks [R3.3, R3.8]
│   └── Program.cs                                   # new DI; SERVICEBUS_VALIDATED_QUEUE_NAME; log scopes [R3.8, R3.9]
├── DatasetProcessingFunction.Application/
│   ├── Commands/ProcessDatasetCommand.cs, …Handler.cs, ProcessDatasetResult.cs   # outcome pipeline [R3.3–R3.10]
│   ├── Interfaces/ ISilverWriter (changed), IQuarantineWriter, IQualityRecordWriter, IProcessingStateStore,
│   │               IDatasetValidatedPublisher, IContractValidator, IProcessingMetricsEmitter (changed)
│   └── Events/DatasetValidatedEvent.cs              # typed CloudEvent [R3.9]
│        (Notifications/DatasetBronzeAvailable* removed)
├── DatasetProcessingFunction.Domain/
│   ├── Aggregates/DatasetProcessingJob.cs           # adapted: owns the row-count invariant and outcome statuses [R3.4]
│   ├── Services/ DataQualityValidator (partitions rows), RowDeduplicator, DataDatePartitioner, QualityAssessor,
│   │             SchemaTransformer (null-safe, no clock fallback, counts blank cells)
│   ├── ValueObjects/ SourceIdentity, RowRejection, ValidationResult (partition), Reconciliation, DataDatePartition,
│   │                 SeriesQuality, QualityAssessment
│   └── Models/VendorSchemaMapping.cs                # optional frequency, earliest timestamp
└── DatasetProcessingFunction.Infrastructure/
    ├── Storage/ SilverWriter (changed), QuarantineWriter, QualityRecordWriter, BlobProcessingStateStore
    ├── Messaging/ ServiceBusDatasetValidatedPublisher (replaces ServiceBusEventPublisher)
    ├── Contracts/ VendoredContractValidator (generalised from DatasetAvailableEventValidator)
    ├── Configuration/ SourceClassSettings; ValidationSettings (`FUTURE_TIMESTAMP_TOLERANCE_MINUTES`, default 0, ValidateOnStart); ProcessingStateSettings (`SOURCE_CLAIM_LEASE_SECONDS` default 300, must exceed `host.json` `functionTimeout`; `SOURCE_BUSY_RETRY_DELAY_SECONDS` default 30; `SOURCE_BUSY_MAX_RESCHEDULES` default 10; all `ValidateOnStart`);
    │                  DataStorageSettings (unchanged keys); resilience pipeline for state/quarantine writes
    └── Telemetry/ProcessingMetricsEmitter.cs        # extended

tests/
├── DatasetProcessingFunction.UnitTests/             # Domain services, handler with fakes, writers against fakes, publisher shape
└── DatasetProcessingFunction.IntegrationTests/      # function trigger wiring with mocked infra: routing table in contracts/ports.md
scripts/seed-azurite.js                              # create `quarantine` container [R3.2]
src/DatasetProcessingFunction/local.settings.json.template   # add QUARANTINE_CONTAINER, SERVICEBUS_VALIDATED_QUEUE_NAME, FUTURE_TIMESTAMP_TOLERANCE_MINUTES
```

**Structure Decision**: no new project. The existing layering already separates Domain, ports and adapters, and every new
piece fits one of them. `schemas/` and root files (`docker-compose.yml`, `.env.example`) are shared contracts and are not
touched (AGENTS.md section 5).

## Workstreams and sequencing

Each workstream starts with failing tests and ends with the gates in `quickstart.md`. Order follows dependency, not the
spec's story order; every row cites the R-number it delivers. `tasks.md` will break these into tasks that each carry the
same tags.

| # | Workstream | R | Depends on | Notes |
| :--- | :--- | :--- | :--- | :--- |
| A | Inbound model widening (Foundational T005–T006); trace parenting, correlation scope, log-scope verification (US5, T047–T054) | R3.8 | none | Widening comes first because every later test needs the event id and `traceparent`. Parenting and scopes are delivered in US5, after the writers exist: quarantine records use the envelope `traceparent` until T053 |
| B | Row partitioning, `RowDeduplicator`, `Reconciliation`, `DatasetProcessingJob` invariant, null-safe transform with blank-cell counts, data-date partitioner, deterministic `ingestion_time` | R3.4, R3.5 | A | Pure Domain; no I/O |
| C | Silver writer by data date and source object; stale-partition deletion; collision tests | R3.5 | B | Delivers the P1 story on its own |
| D | `IContractValidator`, `QuarantineWriter`, reason-code mapping, quarantine layout, seed script, write-resilience pipeline | R3.2 | A, B | Records and event built and validated in `Prepare` before the run's first write; an invalid one dead-letters as `QuarantineRecordInvalid`, `QualityRecordInvalid` or `OutboundEventInvalid` |
| E | Handler outcome pipeline; function routing change; remove data catch blocks; file-level path | R3.3, R3.4 | B, D | Integration test: dead-letter queue empty for data problems |
| F | `QualityAssessor`, declared/inferred frequency, `QualityRecordWriter` | R3.9 / brief FR-11, brief FR-11a | B, C | No gaps (FR-045) |
| G | `DatasetValidatedEvent`, publisher, deterministic id, queue setting rename, remove bronze notification | R3.9 | A, F | Self-validation against vendored schema |
| H | `IProcessingStateStore`, event marker, source pointer, hash and version no-ops, source claim and ETag compare-and-swap | R3.10 | C, E, G | Markers last; crash-after-publish test |
| I | Metrics, spec FR-023 invariant metric, no-op and `dead_letters_by_reason` counters (the alert keys on it), doc/AGENTS updates, manual emulator verification | R3.4, R3.8 | E, H | Closes brief NFR-2 |

Parallelisable once A and B land: C with D, then F with G.

## Risks

| Risk | Mitigation | R |
| :--- | :--- | :--- |
| Behaviour change: blank numeric cells now pass as null (finding A2) | called out in research D7 and the PR description; fixture proves it | R3.4 |
| Parquet.Net bytes may not be stable run to run | explicit byte-equality test in workstream C; if unstable, compare decoded rows and record the limitation | R3.5, R3.10 |
| Re-drive with unchanged bytes after a mapping is published would be a hash no-op | pointer stores `mapping_version`; rule can widen later without migration; flagged to Contract Owner | R3.10 |
| Queue `dataset-validated` absent in shared emulator config/IaC | cannot be changed here; integration tests mock the sender; flagged | R3.9 |
| Two versions of one source processed concurrently | claim before the first write, ETag compare-and-swap on the pointer, superseded rule and `SourceBusy` rescheduling (delayed copy, counter, `SourceBusyExhausted`) (FR-036a, FR-036b); concurrent test T096 | R3.10 |
| Output from the old silver layout sits beside the new one | silver is rebuilt from bronze: the `silver` container is emptied once before the first run with the new layout (operator step, included in T093 and the hand-off note) | R3.5 |
| The silver object name needs an ADR 0001 amendment outside this repo | hand-off task T085 is first in the list and US1 depends on it | R3.5 |
| No run on real data until the quality record exists | file-level quarantines complete without a quality record until US8; no run on real data before US8 is merged | R3.3, R3.9 |

## Complexity Tracking

No constitution violations to justify. The one judgement call (CQRS flag above) is recorded in the table, not here.
