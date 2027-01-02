---

description: "Task list for spec 004: application logs reach the monitoring backend (closes spec 003 SC-008)"
---

# Tasks: Application Logs Reach the Monitoring Backend

**Input**: Design documents from `specs/004-app-logs-export/`
**Prerequisites**: plan.md, spec.md, research.md, data-model.md, contracts/telemetry-attributes.md, quickstart.md
**Tests**: INCLUDED. The service constitution (Principle VII) makes test-first mandatory: each story writes failing tests first, then the code.

## Format: `- [ ] T### [P?] [US#] Description with file path`

- **[P]**: can run in parallel (different files, no dependency on an incomplete task)
- **[US#]**: user story from spec.md. US1 find logs by correlation id and trace id, US2 message context preserved, US3 correlation id on every span, US4 unconfigured/unreachable safety
- Paths are relative to the repo root. `Fn` = `src/DatasetProcessingFunction`, `App` = `src/DatasetProcessingFunction.Application`, `IT` = `tests/DatasetProcessingFunction.IntegrationTests`, `UT` = `tests/DatasetProcessingFunction.UnitTests`
- Gates after every phase: `dotnet build DatasetProcessingFunction.slnx`, `dotnet format DatasetProcessingFunction.slnx --verify-no-changes`, `dotnet test tests/DatasetProcessingFunction.UnitTests/`, `dotnet test tests/DatasetProcessingFunction.IntegrationTests/` (AGENTS.md section 3)
- Do not edit `schemas/`, root `docker-compose.yml` or `.env.example`; no Bicep or `host.json` change is expected (AGENTS.md section 5)
- `TreatWarningsAsErrors` is on in `Fn`; keep it building clean
- Do not add `ConsoleExporter`, the Azure Monitor AspNetCore distro or `AddApplicationInsightsTelemetryWorkerService` (constitution IX)

---

## Phase 1: Setup

- [X] T001 Confirm a green baseline before touching anything: run restore, build, format check, unit and integration tests from the repo root and note the pass counts in the PR description
- [X] T002 Add the test-only package `OpenTelemetry.Exporter.InMemory` (version on the 1.19.x line, matching `OpenTelemetry` 1.19.1 already resolved) to `IT/DatasetProcessingFunction.IntegrationTests.csproj`; do not add it to any `src/` project

---

## Phase 2: Foundational (blocks all user stories)

**Purpose**: make the telemetry wiring reachable from tests without changing behaviour.

- [X] T003 Add `Fn/Telemetry/TelemetryRegistration.cs` with `AddProcessingTelemetry(this IServiceCollection services, IConfiguration configuration)` that contains exactly today's behaviour moved out of `Fn/Program.cs`: `AddOpenTelemetry()`, `WithTracing` (source `DatasetActivitySource.Source.Name`, Azure trace exporter only when `APPLICATIONINSIGHTS_CONNECTION_STRING` is non-blank), `WithMetrics` (meter `ProcessingMetricsEmitter.MeterName`, Azure metric exporter under the same guard), `UseFunctionsWorkerDefaults()`. Also move the `Logging.AddOpenTelemetry(o => o.IncludeScopes = true)` call into a sibling `AddProcessingLogging(this ILoggingBuilder)` in the same file. Also register a singleton `TelemetryExportState` (record with `bool AzureExportEnabled`, `internal` with `InternalsVisibleTo` for `IT` if needed) set from the same connection-string guard, so tests can assert whether Azure export was enabled. Keep the App Insights `Warning+` filter-removal block in `Program.cs`
- [X] T004 Replace the inline OpenTelemetry block in `Fn/Program.cs` (lines ~36-56) with calls to `AddProcessingLogging()` and `AddProcessingTelemetry(builder.Configuration)`. No other `Program.cs` change; `Program.cs` still invokes the wiring before `builder.Build()` (constitution VIII). Run the full gates; behaviour must be identical (no new tests yet)
- [X] T005 Create `IT/Telemetry/TelemetryTestHost.cs` (shared by US1 to US4; ID kept stable, placed here because every story uses it): a helper that builds a `HostApplicationBuilder`, calls `AddProcessingLogging()` and `AddProcessingTelemetry(config)` with a configuration built from a dictionary (connection string absent or supplied by the caller), then appends in-memory exporters via `services.AddOpenTelemetry().WithLogging(l => l.AddInMemoryExporter(logRecords)).WithTracing(t => t.AddInMemoryExporter(spans))`, starts the host and exposes `ILoggerFactory`, the `TelemetryExportState`, the exported `LogRecord` list and the exported `Activity` list. Flush with `ForceFlush` on the providers before reading

**Checkpoint**: refactor merged-ready, shared test host available, all existing tests green.

---

## Phase 3: User Story 1 - Find all log lines for a message by correlation id (Priority: P1) MVP

**Goal**: with monitoring configured, application log lines are exported to the monitoring backend with the message's trace.
**Independent Test**: unit-level in-memory log export test fails before T008 and passes after; then the real-backend check in Phase 7.

### Tests for User Story 1 (write first, confirm they fail)

- [X] T006 [P] [US1] Create `IT/Telemetry/LogExportTests.cs` with a test that logs one line inside an `ILogger.BeginScope` and asserts it reaches the in-memory log exporter exactly once with the severity and message text written (FR-001, FR-005: also assert a Debug and a Warning line both arrive). Add a test that a line logged with an exception exports exception type, message and stack (FR-006)
- [X] T007 [P] [US1] In `IT/Telemetry/LogExportTests.cs` add a test that a log line written while an `Activity` from `DatasetActivitySource` (parent context from a known 32-hex trace id) is current exports with that trace id and the active span id (FR-003). Add a test that exactly one record is exported per log call, which fails if `WithLogging` and `Logging.AddOpenTelemetry` register two providers (research R4.2)

### Implementation for User Story 1

- [X] T008 [US1] In `Fn/Telemetry/TelemetryRegistration.cs` add `.WithLogging(logging => { if (!string.IsNullOrWhiteSpace(connectionString)) logging.AddAzureMonitorLogExporter(o => o.ConnectionString = connectionString); })` to the `AddOpenTelemetry()` chain, same guard and same connection-string variable as traces and metrics. If T007's duplicate test fails, apply the fallback in research R4.2 (set `IncludeScopes` via `Configure<OpenTelemetryLoggerOptions>` and drop the standalone `Logging.AddOpenTelemetry`), then re-run
- [X] T009 [US1] Run the US1 tests and the full gates; all T006/T007 tests must now pass
- [X] T032 [US1] Audit that every outcome path logs its outcome and reason (SC-007, acceptance scenario 3): read `Fn/Functions/ProcessDatasetFunction.cs` and `App/Commands/ProcessDatasetCommandHandler.cs` and list, for each of `Published`, `QuarantinedFile`, `NoOp(cause)` and each dead-letter reason (envelope/contract, `UnknownSchema`, 404, `InvariantViolation`, `QuarantineRecordInvalid`, `QualityRecordInvalid`, `OutboundEventInvalid`, `SourceBusy` reschedule, `SourceBusyExhausted`), the log line that states the outcome and reason, or "missing". Write the table to `specs/004-app-logs-export/research.md` as R4.9
- [X] T033 [US1] For each path marked "missing" in R4.9: first add a failing test in `IT/Functions/` (capture logs with the existing capturing provider pattern from `CorrelationLoggingTests.cs`) asserting one line carrying the outcome and reason code, then add exactly one `ILogger` line (structured properties, no data values) in the code. Do not change any other log content. If R4.9 shows nothing missing, mark this task done with a note

**Checkpoint**: logs leave the process and every outcome states its reason. MVP code-complete; backend proof comes in Phase 7.

---

## Phase 4: User Story 2 - Log lines keep their message context (Priority: P1)

**Goal**: exported records carry the right `CorrelationId`, `EventId` and `MessageId`, never another message's.
**Independent Test**: scope tests against the in-memory log exporter.

### Tests for User Story 2

- [X] T010 [P] [US2] In `IT/Telemetry/LogExportTests.cs` add a test that mirrors `ProcessDatasetFunction`'s scope (`Dictionary<string, object>` with `CorrelationId`, `EventId`, `MessageId`) and asserts the exported record exposes all three with the written values, via the record's attributes or `ForEachScope` (FR-002, SC-004). Record in the test which of the two the library uses (research R4.3)
- [X] T011 [P] [US2] In `IT/Telemetry/LogExportTests.cs` add a test with two messages handled one after the other and a second test handled concurrently (`Task.WhenAll`, async scopes with an `await` between scope open and log call): every record carries only its own message's identifiers (SC-004)
- [X] T012 [P] [US2] In `IT/Telemetry/LogExportTests.cs` add a test that a line logged outside any scope exports without the three identifiers and without error (acceptance scenario 3). Add a test for the nested case used in production (outer scope with three keys, inner scope with `CorrelationId` only, as in `ProcessDatasetCommandHandler`): the record is exported once and `CorrelationId` equals the single value (research R4.3 note)

### Implementation for User Story 2

- [X] T013 [US2] Make T010-T012 pass. Expected to need no production change beyond T008 because `IncludeScopes = true` is already set; if a test fails, fix the registration in `Fn/Telemetry/TelemetryRegistration.cs` only. If scope values are not exported as expected, record the finding in `specs/004-app-logs-export/research.md` R4.3 and adjust `contracts/telemetry-attributes.md`
- [X] T014 [US2] Extend the existing `IT/Functions/CorrelationLoggingTests.cs` (spec 003 T049/T054), which already runs the real `ProcessDatasetFunction` and handler through an OpenTelemetry logging pipeline built by hand: add a case that obtains its logger factory and exporter from `TelemetryTestHost` (T005), so the same assertions run against the production wiring from `AddProcessingTelemetry`/`AddProcessingLogging`. Keep the existing cases unchanged

**Checkpoint**: identifiers verified in-process.

---

## Phase 5: User Story 3 - Every trace record is tied to its message (Priority: P2)

**Goal**: the request span and every child span carry `correlation_id`.
**Independent Test**: span test against the in-memory trace exporter.

### Tests for User Story 3

- [X] T015 [P] [US3] Create `IT/Telemetry/SpanCorrelationTests.cs`: start `dataset.process` with the `correlation_id` tag, then start child spans `dataset.adls.read`, `dataset.csv.parse`, `dataset.validation.run`, `dataset.transform`, `dataset.silver.write`, `dataset.quarantine.write`, `dataset.quality.write`, `dataset.state.write`, `dataset.validated.publish` from `DatasetActivitySource.Source` (including a grandchild); assert every exported span has `correlation_id` equal to the root's (FR-010, SC-005). Must fail before T017
- [X] T016 [P] [US3] In `IT/Telemetry/SpanCorrelationTests.cs` add tests that (a) a span with no `dataset.process` ancestor gets no `correlation_id`, (b) a child that already sets its own `correlation_id` keeps it, (c) a generated fallback correlation id set on the root appears unchanged on children (acceptance scenario 2)

### Implementation for User Story 3

- [X] T017 [US3] Create `Fn/Telemetry/CorrelationIdSpanProcessor.cs`: `sealed class CorrelationIdSpanProcessor : BaseProcessor<Activity>` whose `OnStart` copies the `correlation_id` tag from `activity.Parent` when the activity has none and the parent has a non-empty value (research R4.4). Allocation-free when the parent has no tag
- [X] T018 [US3] Register it in `Fn/Telemetry/TelemetryRegistration.cs` inside `WithTracing` (`tracing.AddProcessor<CorrelationIdSpanProcessor>()` or equivalent), before any exporter so exported spans already carry the tag. Do not change any `StartActivity` call site in `App/Commands/ProcessDatasetCommandHandler.cs`
- [X] T019 [US3] Run the US3 tests and the full gates

**Checkpoint**: spans carry the correlation id.

---

## Phase 6: User Story 4 - Local and unconfigured runs stay quiet and safe (Priority: P2)

**Goal**: no export without configuration; export problems never affect processing.
**Independent Test**: guard tests with empty and unreachable settings.

### Tests for User Story 4

- [X] T020 [P] [US4] Create `IT/Telemetry/TelemetryGuardTests.cs`: with the connection string absent, empty and whitespace, build the host, log a line, start and stop a span, and assert no exception and `TelemetryExportState.AzureExportEnabled == false`; with a non-blank connection string assert it is `true` (FR-007)
- [X] T021 [P] [US4] In `IT/Telemetry/TelemetryGuardTests.cs` add a test with a syntactically valid but unreachable connection string (for example `InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=https://127.0.0.1:1/`): logging 100 lines and disposing the host must neither throw nor take longer than a few seconds (FR-008, FR-009; research R4.5). Mark with a generous timeout so it is not flaky
- [X] T022 [P] [US4] In `IT/Telemetry/TelemetryGuardTests.cs` add a test that a record logged just before host disposal is flushed to the in-memory exporter (FR-009)

### Implementation for User Story 4

- [X] T023 [US4] Make T020-T022 pass. Expected to need no production change; if the unreachable-endpoint test hangs, configure the exporter's offline storage / timeouts in `Fn/Telemetry/TelemetryRegistration.cs` and record the choice in `research.md` R4.5
- [X] T024 [US4] Run the existing end-to-end tests in `IT/ProcessDatasetEndToEndTests.cs` and `IT/Functions/` unchanged and confirm they pass with the new registration present (FR-008, SC-006)

**Checkpoint**: safe by default.

---

## Phase 7: Real-backend verification and documentation

**Purpose**: close SC-008 with evidence (FR-013, SC-001 to SC-003, SC-007, SC-008). Needs a throwaway Application Insights resource and the emulator stack; the owner runs these steps (as in T093), Claude records what is pasted back.

- [X] T025 Review current log statements for sensitive content before enabling export anywhere shared: grep `src/` for `Log(Information|Debug|Warning|Error|Critical)` and `LogError` calls that interpolate connection strings, SAS tokens, keys, file contents or full row values; fix or list any finding in the PR (FR-011, research R4.7)
- [ ] T026 Run the real-backend check from `specs/004-app-logs-export/quickstart.md` section 2: at least 3 non-no-op runs, plus one quarantined file and one no-op re-run. Capture sender output (`sent_at`, event id, correlation id, traceparent), the three Application Insights queries from `contracts/telemetry-attributes.md`, and per-run `ingestion_time()` minus `sent_at`. For SC-001, count the lines for the message in the `func start` console (filter on the correlation id) and compare with the `traces` row count for the same correlation id; they must match. Also confirm each quarantined, no-op and dead-lettered run shows its outcome and reason line (SC-007, R4.9)
- [ ] T027 Update `specs/003-silver-quarantine-quality/verification.md`: SC-008 table rows "Every log line for the message carries correlation_id" and "Where observed and how long it took" become Verified or remain Not verified with the measured values; mark Finding 4 resolved by spec 004; update the "Open points" bullet. Mark each row Verified only if observed
- [ ] T028 Correct `specs/004-app-logs-export/contracts/telemetry-attributes.md` and research R4.3 with the actual `customDimensions` key names seen in the backend
- [X] T029 [P] Add one line to `AGENTS.md` section 4 (Logging/OTel convention): logs, traces and metrics are all exported by the Azure Monitor exporter under the connection-string guard, and `correlation_id` is set on every span by `CorrelationIdSpanProcessor`. Do not touch the stale line 5 or the test-message script (spec 003 follow-ups 2 and 3, out of scope here)
- [X] T030 Final gates: build, `dotnet format --verify-no-changes`, unit and integration tests; confirm `git status` shows no `local.settings.json`, `.env` or Azurite data
- [ ] T031 Cleanup reminders for the owner (not code): empty `APPLICATIONINSIGHTS_CONNECTION_STRING` in `local.settings.json`; delete the throwaway Application Insights resource group; empty the `silver` container once if the layout changed since the last run

---

## Dependencies & Execution Order

- Phase 1 then Phase 2 first. Phase 2 (including the shared test host T005) blocks everything.
- US1 (Phase 3) is the MVP and also provides the log pipeline US2 asserts on; US2 depends on T008. T032/T033 (outcome-line audit) need T009 only and gate T026.
- US3 (Phase 5) is independent of US1/US2 (separate processor, separate test file); it only needs Phase 2.
- US4 (Phase 6) needs T008 (log guard) and T018 (span processor) to be meaningful; run it last of the code stories.
- Phase 7 needs all code stories merged and a deployable build; T025 can run any time after Phase 2.

```text
T001 -> T002 -> T003 -> T004 -> T005 -> {T006,T007} -> T008 -> T009 -> T032 -> T033
                                  T008 -> {T010,T011,T012} -> T013 -> T014
                         T005 -> {T015,T016} -> T017 -> T018 -> T019
              {T008,T018} -> {T020,T021,T022} -> T023 -> T024
              all code (incl. T033) -> T025 -> T026 -> T027 -> T028 -> T029 -> T030 -> T031
```

## Parallel Execution Examples

- Task IDs are stable, not execution-ordered: T005 sits in Phase 2 and T032/T033 in Phase 3; run in phase order.
- After T005: T006 and T007 together (same file, write sequentially but independent cases), and T015/T016 in parallel with them (different file).
- After T008: T010, T011, T012 in parallel as separate test cases; T020, T021, T022 likewise.
- T025 and T029 can be done while waiting for the owner's backend runs.

## Implementation Strategy

1. **MVP**: Phases 1-3 (T001-T009, T032-T033). Logs reach the backend; this alone fixes the reported defect.
2. Add US2 (T010-T014) to lock the identifiers with tests, then US3 (T015-T019) for span correlation and US4 (T020-T024) for safety.
3. Phase 7 last: real-backend proof and records. SC-008 is only declared met after T026/T027, with measured times.
4. Each phase ends with the full gates; keep each phase a small PR if preferred.
