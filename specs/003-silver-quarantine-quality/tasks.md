---

description: "Task list for spec 003: silver by data date, quarantine, idempotent processing, quality record"
---

# Tasks: Silver by Data Date, Quarantine, Idempotent Processing and Quality Record

**Input**: Design documents from `specs/003-silver-quarantine-quality/`
**Prerequisites**: plan.md, spec.md, research.md, data-model.md, contracts/, quickstart.md
**Tests**: INCLUDED. The service constitution (Principle VII) makes test-first mandatory: each story writes failing tests first.
**R-numbers**: every task ends with its R-number in brackets, from `contract-migration.md`. `[R3.*]` means the task serves all in-scope R-numbers. The quality record has no R-number of its own and is tagged `[R3.9 / brief FR-11]` (spec, Scope). No new R-numbers are minted.

## Format: `- [ ] T### [P?] [US#] Description with file path [R-number]`

- **[P]**: can run in parallel (different files, no dependency on an incomplete task)
- **[US#]**: user story from spec.md. US1 R3.5, US2 R3.2, US3 R3.3, US4 R3.4, US5 R3.8, US6 R3.9, US7 R3.10, US8 quality record
- Paths are relative to the repo root. `App` = `src/DatasetProcessingFunction.Application`, `Dom` = `src/DatasetProcessingFunction.Domain`, `Infra` = `src/DatasetProcessingFunction.Infrastructure`, `Fn` = `src/DatasetProcessingFunction`, `UT` = `tests/DatasetProcessingFunction.UnitTests`, `IT` = `tests/DatasetProcessingFunction.IntegrationTests`
- Gates after every phase: `dotnet build DatasetProcessingFunction.slnx`, `dotnet format DatasetProcessingFunction.slnx --verify-no-changes`, unit tests, integration tests (AGENTS.md section 3)
- Do not edit `schemas/`, root `docker-compose.yml` or `.env.example` (shared contracts, AGENTS.md section 5)
- **Task IDs are stable, not execution-ordered.** Tasks added after the first draft (T085 onward) keep their number and appear where they belong in the phases; execution order is the phase order and the dependency graph below.
- "brief FR-n" always means the Layer 2 brief; unprefixed `FR-0nn` means this spec.

---

## Phase 1: Setup

- [x] T085 **Contract Owner hand-off (first task; US1 depends on it).** Write `specs/003-silver-quarantine-quality/handoff-adr-0001-silver-naming.md` asking the Contract Owner to amend ADR 0001 so silver objects are named `{dataset_id}/{data_date}/{source_object_id}.parquet`, with `source_object_id` = first 16 hex chars of SHA-256 over `data.source_url`, `data_date` = UTC date, and `silver_path` naming the `{dataset_id}/` prefix; include the collision evidence (site 9068 `_v1`/`_v2`, date-range chunks) and research D1. Record the amendment's reference in the PR description; do not start US1 until it is accepted or the Contract Owner has said to proceed [R3.5] Done differently: the hand-off file was not written; the ADR 0001 amendment (ADR-0001-A) was made and merged directly in the workspace root repo (#21) and the silver layout was implemented to it in US1.
- [x] T001 Run the baseline gates (restore, build, format check, unit and integration tests) and record which tests pass before any change, in the PR description draft [R3.*]
- [x] T002 [P] Create the shared in-memory test fakes folder `UT/Fakes/` with `InMemoryBlobContainer` (put, get, delete, list by prefix, ETag support, delete-by-prefix) used by every writer and state-store test [R3.*]

---

## Phase 2: Foundational (blocks all user stories)

**Purpose**: pieces every story consumes. No story work starts until this phase is green.

- [x] T003 [P] Write failing tests for `SourceIdentity` (derives `DatasetId` as `{site_id}_{category}`; `SourceObjectId` is the first 16 lowercase hex chars of SHA-256 over the UTF-8 `source_url`; identical across versions, different for `_v1` vs a different file) in `UT/Domain/SourceIdentityTests.cs` [R3.5]
- [x] T004 Implement `SourceIdentity` value object in `Dom/ValueObjects/SourceIdentity.cs` [R3.5]
- [x] T005 [P] Write failing tests that the widened inbound model deserialises `id`, `traceparent`, `ingestion_timestamp`, `mapping_version`, and `data.version`, `data.file_hash`, `data.source_url`, `data.site_id`, `data.category` from the vendored example events, in `UT/Functions/DatasetAvailableEventModelTests.cs` (if `UnitTests` has no project reference to the Functions project, put this test in `IT/Functions/` instead of adding the reference) [R3.8, R3.10]
- [x] T006 Widen `DatasetAvailableEvent`/`DatasetAvailableEventData` in `Fn/Functions/ProcessDatasetFunction.cs` and add `EventId`, `TraceParent`, `IngestionTimestamp`, `MappingVersion`, `SourceUrl`, `Version`, `FileHash`, `SiteId`, `Category` to `App/Commands/ProcessDatasetCommand.cs`; update the existing handler tests' command construction [R3.8, R3.10]
- [x] T007 [P] Write failing tests for `IContractValidator` (loads a vendored schema eagerly at construction, fails construction if the file is missing or invalid, returns errors, no dependency on `format` packages, unknown `data` fields accepted) in `UT/Infrastructure/Contracts/VendoredContractValidatorTests.cs` [R3.2, R3.9]
- [x] T008 Add `App/Interfaces/IContractValidator.cs` and `Infra/Contracts/VendoredContractValidator.cs`, generalising the loading and evaluation of `DatasetAvailableEventValidator` without changing its behaviour; keep `DatasetAvailableEventValidatorTests` and `…EagerLoadingTests` green [R3.2, R3.9]
- [x] T009 [P] Replace `ProcessDatasetResult` with the outcome type `Published | QuarantinedFile | NoOp(cause)` in `App/Commands/ProcessDatasetResult.cs` and adapt callers and tests (behaviour unchanged for now) [R3.3]
- [x] T010 [P] Add Polly v8 pipelines `state-write` and `quarantine-write` (same retry shape as `adls-read`: 2 retries, exponential, jitter, transient statuses only) in `Infra/Configuration/ServiceCollectionExtensions.cs`, with a test that 404/412 are not retried, in `UT/Infrastructure/Configuration/WriteResilienceTests.cs` [R3.2, R3.10]

**Checkpoint**: foundation green, existing tests unchanged in outcome.

---

## Phase 3: User Story 1: Silver by data date, no source overwrites another (Priority: P1) 🎯 MVP

**Goal**: silver is partitioned by UTC data date, keyed per source file, re-run safe. [R3.5]
**Independent test**: process a two-date fixture twice, then two different sources with the same dataset and date; inspect silver only.
**Depends on**: Foundational and T085 (ADR 0001 amendment for the silver object name).

### Tests first (must fail before implementation)

- [x] T011 [P] [US1] `DataDatePartitioner` tests: N dates give N partitions; 23:59:59Z vs 00:00:00Z split; mixed offsets convert to UTC; result identical for shuffled input; rows ordered by (timestamp, source row index) in `UT/Domain/DataDatePartitionerTests.cs` [R3.5]
- [x] T012 [P] [US1] `SchemaTransformer` tests: unparseable timestamp throws instead of using the clock; `ingestion_time` equals the supplied event `ingestion_timestamp`, not `UtcNow` in `UT/Domain/SchemaTransformerTests.cs` [R3.5]
- [x] T013 [P] [US1] `SilverWriter` tests: object name is `{dataset_id}/{yyyy-MM-dd}/{source_object_id}.parquet`; two sources with the same dataset and date both survive; re-run replaces only its own object; stale partitions passed in `previousPartitions` are deleted; written bytes are identical across two runs of equal input; returned root URI is the `{dataset_id}/` prefix; zero rows writes no object but still deletes stale ones, in `UT/Infrastructure/SilverWriterTests.cs` [R3.5]
- [x] T014 [P] [US1] Handler test: a two-date fixture yields exactly two partitions and re-running changes neither the partition set nor counts, in `UT/Application/ProcessDatasetCommandHandlerTests.cs` [R3.5]

### Implementation

- [x] T015 [P] [US1] Add `DataDatePartition` and `DataDatePartitioner` in `Dom/ValueObjects/DataDatePartition.cs` and `Dom/Services/DataDatePartitioner.cs` [R3.5]
- [x] T016 [US1] Update `Dom/Services/SchemaTransformer.cs` and `Dom/Services/RecordEnricher.cs`: remove the `UtcNow` fallbacks, take `ingestion_time` from the caller (research D5, D6) [R3.5]
- [x] T017 [US1] Change `App/Interfaces/ISilverWriter.cs` to accept `SourceIdentity`, the partitions, and `previousPartitions`, returning `SilverWriteResult(RootUri, Partitions, RecordCount)`; rewrite `Infra/Storage/SilverWriter.cs` (one row group per partition, deterministic ordering, delete stale after writing new) [R3.5]
- [x] T018 [US1] Wire the handler in `App/Commands/ProcessDatasetCommandHandler.cs`: derive `SourceIdentity`, group by data date, pass the event `ingestion_timestamp`, pass an empty `previousPartitions` until T076, drop the processing-date path [R3.5]
- [x] T019 [US1] Update the `ISilverWriter` registration and any caller in `Infra/Configuration/ServiceCollectionExtensions.cs`; update `scripts/seed-azurite.js` fixtures only if a path assumption breaks [R3.5]

**Checkpoint**: US1 green; processing may now run over several files per category.

---

## Phase 4: User Story 2: Quarantine layer with a validated reason record (Priority: P2)

**Goal**: rejected data can be written to `quarantine` with a contract-valid `reason.json`. [R3.2]
**Independent test**: feed a file-level reject through the writer and inspect the container.

### Tests first

- [x] T020 [P] [US2] `ReasonCodes` tests: mapping from validator rule names to codes (`RequiredField`→`MISSING_REQUIRED_FIELD`, `NumericParse`→`TYPE_MISMATCH`, `NumericRange`→`VALUE_OUT_OF_RANGE`, timestamp parse→`TIMESTAMP_UNPARSEABLE`); every code matches `^[A-Z][A-Z0-9_]{2,63}$`; an unknown new code is accepted by shape in `UT/Domain/ReasonCodesTests.cs` [R3.2]
- [x] T021 [P] [US2] `QuarantineWriter` tests: file scope writes exactly `reason.json` + `source.csv` under `{dataset_id}/{source_object_id}/v{version}/`; `reason.json` carries reason code, scope, source identity (device `null`), `correlation_id`, `traceparent`, `quarantined_by = processing-func`, `quarantined_at`, schema/mapping version when resolved, and open `detail`; row scope states `record_count ≥ 1` and caps `rows[]` at 100; a record that fails the contract is never written and `Prepare` throws `QuarantineRecordInvalidException` before any blob is touched; rewriting a version replaces only its own prefix; two sources and two versions do not overwrite each other, in `UT/Infrastructure/QuarantineWriterTests.cs` [R3.2]
- [x] T090 [P] [US2] Test that an unknown reason code (for example `UNMAPPED_SCHEMA`) flows through `QuarantineWriter` unchanged: the `reason.json` validates, is written, and no enum or message contract is consulted; a code that breaks the pattern (lowercase, too short) is rejected by `Prepare`, in `UT/Infrastructure/QuarantineWriterTests.cs` [R3.2]

### Implementation

- [x] T022 [P] [US2] Add `Dom/ValueObjects/ReasonCodes.cs` (known codes plus the mapping function; vocabulary stays open) [R3.2]
- [x] T023 [US2] Add `App/Interfaces/IQuarantineWriter.cs`, `Infra/Storage/QuarantineWriter.cs` `Dom/Exceptions/DeterministicDefectException.cs` (abstract base with a `Reason` string; the function dead-letters any subclass, T095) and `Dom/Exceptions/QuarantineRecordInvalidException.cs` (reason `QuarantineRecordInvalid`). The writer has two steps: `Prepare` builds the `reason.json` record in memory and validates it with `IContractValidator` against `schemas/contracts/quarantine-record.v1.json`, throwing `QuarantineRecordInvalidException` (a deterministic defect, never retried; research D15) when it fails; `WriteAsync` takes only a prepared record and writes under the Polly `quarantine-write` pipeline, with URIs from the blob client. The handler calls `Prepare` before the run's first write (T045). Until T053 the record's `traceparent` is the **envelope** `traceparent` from the command [R3.2]
- [x] T024 [US2] Register `IQuarantineWriter` and the `quarantine` container setting use in `Infra/Configuration/ServiceCollectionExtensions.cs` (settings already carry `QuarantineContainer`) [R3.2]
- [x] T025 [P] [US2] Create the `quarantine` container in `scripts/seed-azurite.js` and add `QUARANTINE_CONTAINER` to `Fn/local.settings.json.template` [R3.2]

**Checkpoint**: quarantine writes work and are contract-valid; nothing calls them yet.

---

## Phase 5: User Story 3: Messages dead-letter, data is quarantined (Priority: P3)

**Goal**: data problems quarantine and complete; message problems dead-letter; unknown exceptions retry. [R3.3]
**Independent test**: integration suite with one unparseable envelope and one readable-but-invalid file.
**Depends on**: US2.

### Tests first

- [x] T026 [P] [US3] Integration routing tests asserting the table in `contracts/ports.md`: invalid envelope, unknown type, invalid path, unknown schema, source 404 dead-letter and write nothing to quarantine; empty, header-only, UTF-16, unparseable CSV quarantine, leave the dead-letter queue empty and complete; an unrecognised exception is neither completed nor dead-lettered, in `IT/Functions/FailureRoutingTests.cs` [R3.3]
- [x] T027 [P] [US3] Handler tests: `EmptyDatasetException`, `UnsupportedEncodingException` and an unparseable CSV each return `QuarantinedFile` with codes `EMPTY_DATASET`, `UNSUPPORTED_ENCODING`, `UNPARSEABLE_CSV`; file bytes are quarantined as `source.csv`, in `UT/Application/ProcessDatasetCommandHandlerTests.cs` [R3.3, R3.2]
- [x] T028 [P] [US3] `CsvParserService` test: a structurally broken CSV raises `UnparseableCsvException` carrying the underlying message, in `UT/Domain/CsvParserServiceTests.cs` [R3.3]

### Implementation

- [x] T029 [P] [US3] Add `Dom/Exceptions/UnparseableCsvException.cs` and wrap CsvHelper structural failures with it in `Dom/Services/CsvParserService.cs` [R3.3]
- [x] T030 [US3] Read the source stream once into memory in `App/Commands/ProcessDatasetCommandHandler.cs`; catch the three domain exceptions and call `IQuarantineWriter.WriteFileAsync`, returning `QuarantinedFile`; keep `UnknownSchemaException` and storage 404 propagating [R3.3, R3.2]
- [x] T031 [US3] Remove the `EmptyDataset`, `UnsupportedEncoding` and `ValidationFailed` catch blocks from `Fn/Functions/ProcessDatasetFunction.cs`; map `Published`/`QuarantinedFile`/`NoOp` to `CompleteMessageAsync`; keep `DeserializationFailed`, `InvalidStoragePath`, `UnknownSchema`, `SourceFileNotFound`, non-transient Service Bus dead-letters; rethrow everything else [R3.3]
- [x] T032 [US3] Keep each remaining message-level dead-letter reason distinct and operator-readable (`UnrecognizedEventType`, `EnvelopeValidationFailed`, `DeserializationFailed`, `InvalidStoragePath`, `UnknownSchema`, `SourceFileNotFound`): assert each reason string and JSON detail in `IT/Functions/FailureRoutingTests.cs`; `DatasetValidationException` stays until T046 removes it [R3.3]

**Checkpoint**: acceptance criteria 3 and 4 of the brief hold with the dead-letter queue empty for data problems.
**Interim state, stated plainly**: until US8 (T062) lands, a file-level quarantine writes the quarantine object and completes the message **without** the quality record that FR-017 and FR-039a require. That gap is closed by the quality record that arrives with US8. **No run on real data happens before US8 is merged.** Ship US3 only inside the Increment 2 + Increment 3 sequence below, never to an environment that processes real files on its own.

---

## Phase 6: User Story 4: Row-level quarantine (Priority: P4)

**Goal**: valid rows reach silver, invalid rows reach quarantine, the numbers reconcile. [R3.4]
**Independent test**: fixtures for K=0, 0<K<N, K=N.
**Depends on**: US1, US2, US3.

### Tests first

- [x] T033 [P] [US4] `DataQualityValidator` partition tests: accepted vs rejected with per-row reason codes; blank optional numeric cell is accepted as null; present non-numeric is `TYPE_MISMATCH`; out of range is `VALUE_OUT_OF_RANGE`; missing required is `MISSING_REQUIRED_FIELD`; bad timestamp `TIMESTAMP_UNPARSEABLE`; timestamp later than processing time plus `FUTURE_TIMESTAMP_TOLERANCE_MINUTES` (default 0; boundary tested at 0 and at a positive value) or before the mapped earliest timestamp is `TIMESTAMP_OUT_OF_RANGE`; a mapped column absent from the header (non pass-through) is a file-level `SCHEMA_VALIDATION_FAILED`; rejected `row_index` is zero-based, in `UT/Domain/DataQualityValidatorTests.cs` [R3.4]
- [x] T034 [P] [US4] `RowDeduplicator` tests: identical duplicates keep the first and are counted; any value difference quarantines every row of the key as `DUPLICATE_CONFLICT`; a group of two equal plus one different is wholly conflicting; result is independent of row order, in `UT/Domain/RowDeduplicatorTests.cs` [R3.4]
- [x] T035 [P] [US4] `Reconciliation` tests: `accepted + rejected + identical duplicates = source rows` passes; any mismatch throws `InvariantViolationException` carrying the four counts, in `UT/Domain/ReconciliationTests.cs` [R3.4]
- [x] T086 [P] [US4] Update `UT/Domain/DatasetProcessingJobTests.cs` first (existing tests stay for the transitions that survive): the aggregate accepts the partitioned validation result; `RecordReconciled` passes when source = silver + quarantine + identical duplicates and throws `InvariantViolationException` otherwise, leaving status `Failed` and no outputs recorded; a file-level rejection moves the job to a `FileQuarantined` status; `RecordWritten` takes a silver path (the `BronzePath` name is gone) [R3.4]
- [x] T088 [P] [US4] `ValidationSettings` tests: `FUTURE_TIMESTAMP_TOLERANCE_MINUTES` defaults to 0; a negative, non-numeric or fractional value fails host start (options `ValidateOnStart`), not the first message, in `UT/Infrastructure/Configuration/ValidationSettingsTests.cs` [R3.4]
- [x] T094 [P] [US4] Integration test for the two deterministic defects of this story: a reconciliation mismatch and a contract-invalid `reason.json` are each dead-lettered immediately with reason `InvariantViolation` and `QuarantineRecordInvalid` and a JSON detail naming dataset, event id and cause; nothing is written to silver, quarantine or quality; the message is not retried (delivery count stays 1); the `dead_letters_by_reason` counter increments; a genuinely unknown exception is still rethrown, in `IT/Functions/DeterministicDefectRoutingTests.cs` [R3.4, R3.2, R3.3, R3.9]
- [x] T036 [P] [US4] `SchemaTransformer` test: a blank cell yields null, never 0, in `UT/Domain/SchemaTransformerTests.cs` [R3.4]
- [x] T037 [P] [US4] Handler tests for K=0 (nothing quarantined), 0<K<N (silver N-K, quarantine K, completed), K=N (nothing in silver, N quarantined, `Published` with zero records), invariant and both prepared records checked before any write, and a mismatch or an invalid `reason.json` leaves no silver, quarantine or quality output (assert the fake container is empty), in `UT/Application/ProcessDatasetCommandHandlerTests.cs` [R3.4, R3.2]

### Implementation

- [x] T038 [P] [US4] Add `Dom/ValueObjects/RowRejection.cs` and rework `Dom/ValueObjects/ValidationResult.cs` into a partition with `Accepted`, `Rejected`, `IdenticalDuplicates`, optional `FileRejection` [R3.4]
- [x] T039 [P] [US4] Add optional `EarliestTimestamp` to `Dom/Models/VendorSchemaMapping.cs` (null in `PVDAQ-v1.json`; do not edit `schemas/`) [R3.4]
- [x] T040 [US4] Rework `Dom/Services/DataQualityValidator.cs` to return the partition per research D7 and D8 and keep the pass-through behaviour [R3.4]
- [x] T041 [P] [US4] Add `Dom/Services/RowDeduplicator.cs` [R3.4]
- [x] T042 [P] [US4] Add `Dom/ValueObjects/Reconciliation.cs` and `Dom/Exceptions/InvariantViolationException.cs` (derives from `DeterministicDefectException`, reason `InvariantViolation`; needs T023) [R3.4]
- [x] T043 [US4] Make `Dom/Services/SchemaTransformer.cs` null-safe for blank numeric cells and update `Infra/Storage/SilverWriter.cs` column builders to write nulls (mapped types are already nullable) [R3.4]
- [x] T044 [US4] Add `QuarantineWriter.WriteRowsAsync` writing `rows.csv` (verbatim rows plus `_row_index`, `_reason_code`) and a row-scope `reason.json` with the common or `SCHEMA_VALIDATION_FAILED` record code, in `Infra/Storage/QuarantineWriter.cs` and `App/Interfaces/IQuarantineWriter.cs`; extend `UT/Infrastructure/QuarantineWriterTests.cs` first [R3.4, R3.2]
- [x] T045 [US4] Handler, in `App/Commands/ProcessDatasetCommandHandler.cs`, in this order: validate → dedupe → reconcile through `DatasetProcessingJob` → transform accepted → group by data date → **`Prepare` the row-scope `reason.json` (and, once US8 lands, build and validate the quality record) before the first write** → silver → quarantine rows. An `InvariantViolationException` or `QuarantineRecordInvalidException` therefore surfaces with nothing written, and is not caught here; the function dead-letters it (T095). A file-level rejection from the validator takes the T030 path [R3.4, R3.2]
- [x] T087 [US4] Adapt `Dom/Aggregates/DatasetProcessingJob.cs` and `Dom/Enums/ProcessingStatus.cs`: the aggregate owns the row-count invariant (`RecordReconciled(Reconciliation)`), takes the partitioned `ValidationResult`, adds `FileQuarantined`, renames `BronzePath` to `SilverPath`; the handler (T045) creates the job and drives it. Do not retire the aggregate [R3.4]
- [x] T089 [US4] Add `Infra/Configuration/ValidationSettings.cs` (`FUTURE_TIMESTAMP_TOLERANCE_MINUTES`, default 0, `ValidateOnStart`), register it, pass the tolerance to `Dom/Services/DataQualityValidator.cs`, and add the key to `Fn/local.settings.json.template` [R3.4]
- [x] T095 [US4] In `Fn/Functions/ProcessDatasetFunction.cs` catch `DeterministicDefectException` (all four: `InvariantViolation`, `QuarantineRecordInvalid`, `QualityRecordInvalid`, `OutboundEventInvalid`) and dead-letter with the exception's reason and a JSON detail (dataset, event id, counts or contract errors); increment `dead_letters_by_reason` (the alert in T080 keys on it); do not retry; leave the generic `catch (Exception)` rethrow for genuinely unknown failures [R3.4, R3.2, R3.3, R3.9]
- [x] T046 [US4] Remove `App/Commands/DatasetValidationException.cs` and its remaining references and tests [R3.4, R3.3]

**Checkpoint**: brief criteria 1, 2, 3, 9 (empty, header-only, all invalid, duplicates, out-of-order, unit conversion) covered.

---

## Phase 7: User Story 5: Follow one message end to end (Priority: P5)

**Goal**: the processing span joins the producer's trace and every log line carries the correlation id. [R3.8]
**Independent test**: one message with a known `traceparent`; scrape logs and the outbound event.
**Depends on**: Foundational (T006); the outbound half completes after US6.

### Tests first

- [x] T047 [P] [US5] Tests for a `TraceContext` helper: application property wins over the envelope; envelope is the fallback; invalid or all-zero values are rejected; the current-activity `traceparent` is formatted `00-{trace}-{span}-{flags}`, in `UT/Application/TraceContextTests.cs` [R3.8]
- [x] T048 [P] [US5] Handler test: `dataset.process` `TraceId` equals the inbound `traceparent` trace-id, in `UT/Application/ProcessDatasetCommandHandlerTests.cs` [R3.8]
- [x] T049 [P] [US5] Log scrape test: every log line from `ProcessDatasetFunction` and the handler for one message carries that message's `correlation_id` (not a per-call generated id), in `IT/Functions/CorrelationLoggingTests.cs` [R3.8]
- [x] T050 [P] [US5] Quarantine record test: `traceparent` in `reason.json` belongs to the same trace as the processing span, in `UT/Infrastructure/QuarantineWriterTests.cs` [R3.8, R3.2]

### Implementation

- [x] T051 [US5] Add `App/Tracing/TraceContext.cs` (parse with `ActivityContext.TryParse`, format current activity, fallback to inbound) [R3.8]
- [x] T052 [US5] In `Fn/Functions/ProcessDatasetFunction.cs` read `traceparent` from `message.ApplicationProperties` first, then the envelope; open a logging scope with `CorrelationId`, `EventId`, `MessageId` as soon as the envelope validates; pass `TraceParent` in the command [R3.8]
- [x] T053 [US5] Start `dataset.process` with the parsed parent context (`ActivityKind.Consumer`) in `App/Commands/ProcessDatasetCommandHandler.cs`; use `TraceContext` for quarantine records [R3.8]
- [x] T054 [US5] Verify and, if absent, add `builder.Logging.AddOpenTelemetry(o => o.IncludeScopes = true)` in `Fn/Program.cs`; extend T049 to prove scopes survive the configured pipeline, not only an in-memory logger (research finding A6) [R3.8]

**Checkpoint**: trace-id equality and correlation-in-logs pass; outbound `correlation_id` assertion joins in T065.

---

## Phase 8: User Story 8: Quality record (Priority: P8; built before US6 because `quality_ref` needs it)

**Goal**: one deterministic quality record per dataset version, no ML dependency. [R3.9 / brief FR-11, brief FR-11a]
**Independent test**: regular, irregular, sparse and declared-frequency fixtures through `QualityAssessor`.
**Depends on**: US1, US4.

### Tests first

- [x] T055 [P] [US8] `QualityAssessor` tests: median interval snapped to 1/5/10/15/30/60 with ties to the smaller step, `frequency_source = inferred`; declared frequency wins and sets `frequency_mismatch` when the inferred step differs; fewer than 3 timestamps is `undetermined` with null frequency and completeness; completeness ratio over the series' own range; blank cells do not count as present; counts, quarantine by reason, observed range, timezone basis (`assumed_utc`, `explicit_offset`, `mixed`), no gap fields, in `UT/Domain/QualityAssessorTests.cs` [R3.9 / brief FR-11, brief FR-11a]
- [x] T056 [P] [US8] `QualityRecordWriter` tests: path `_quality/{dataset_id}/{source_object_id}/v{version}.json`; validates against the proposed schema before writing; re-run replaces the single record and differs only in `processed_at`; two sources do not overwrite; file-level outcome writes a record with `file_reason_code`, empty series and zero silver, in `UT/Infrastructure/QualityRecordWriterTests.cs` [R3.9 / brief FR-11, R3.5]
- [x] T057 [P] [US8] Test that the schema embedded in `Infra` is byte-identical to `specs/003-silver-quarantine-quality/contracts/quality-record.v1.schema.json`, in `UT/Infrastructure/QualityRecordSchemaParityTests.cs` [R3.9 / brief FR-13]
- [x] T091 [P] [US8] Blank-cell count tests: for a fixture with blank optional numeric cells in two of several columns, each series' `blank_cells_as_null` equals the number of blank cells of **accepted** rows in that column, columns without blanks report 0, blanks in quarantined rows are not counted, and the count appears in the written record and validates against the schema, in `UT/Domain/QualityAssessorTests.cs` and `UT/Infrastructure/QualityRecordWriterTests.cs` [R3.9 / brief FR-11, R3.4]
- [x] T058 [P] [US8] Handler test: quality is produced with no network access to any AI/ML service and a dataset with a declared frequency flows end to end, in `UT/Application/ProcessDatasetCommandHandlerTests.cs` [R3.9 / brief FR-12]

### Implementation

- [x] T059 [P] [US8] Add `SeriesQuality`, `QualityAssessment` in `Dom/ValueObjects/` and `Dom/Services/QualityAssessor.cs`; add optional `ExpectedFrequencyMinutes` to `Dom/Models/VendorSchemaMapping.cs` [R3.9 / brief FR-11, brief FR-11a]
- [x] T060 [P] [US8] Add `Infra/Configuration/SourceClassSettings.cs` (default `PVDAQ` → `historical-static`, overridable by configuration) and wire into DI [R3.9 / brief FR-11]
- [x] T061 [US8] Add `App/Interfaces/IQualityRecordWriter.cs`, `Infra/Storage/QualityRecordWriter.cs` and the embedded copy `Infra/Contracts/quality-record.v1.json`; add the writer to DI [R3.9 / brief FR-11, brief FR-13]
- [x] T092 [US8] Count blank-to-null cells per mapped column: `Dom/Services/SchemaTransformer.cs` (or the validator) returns a per-column blank count for accepted rows, `Dom/Services/QualityAssessor.cs` copies it into each `SeriesQuality.BlankCellsAsNull`, and `QualityRecordWriter` serialises it as `blank_cells_as_null` [R3.9 / brief FR-11, R3.4]
- [x] T062 [US8] Handler: in the `Prepare` step assess the quality record and validate it against its schema **before the run's first write**; a failure throws the new `Dom/Exceptions/QualityRecordInvalidException.cs` (derives from `DeterministicDefectException`, reason `QualityRecordInvalid`, dead-lettered at once by T095, never retried); write it after silver and quarantine, also for file-level quarantine (FR-039a), and carry the record URI in the result as `QualityUri` [R3.9 / brief FR-11]

**Checkpoint**: every processed version has exactly one quality record; FR-017's "quality written before complete" now holds.

---

## Phase 9: User Story 6: Valid `dataset-validated` CloudEvent (Priority: P6)

**Goal**: publish the contract-valid event after all writes. [R3.9]
**Independent test**: capture the sent message and validate it against the vendored schema.
**Depends on**: US5 (trace), US8 (`quality_ref`).

### Tests first

- [x] T063 [P] [US6] Publisher tests: the JSON validates against `schemas/contracts/dataset-validated.v1.json`; `application/cloudevents+json`; `MessageId` = event `id`; `CorrelationId` set; `traceparent` application property; no `bronze_path`/`published_at`; an event that fails validation throws `OutboundEventInvalidException` and is never sent, in `UT/Infrastructure/ServiceBusDatasetValidatedPublisherTests.cs` [R3.9]
- [x] T097 [P] [US6] Handler `Prepare` tests: the quality record and the outbound event are each built and validated before the first write; a schema-invalid quality record throws `QualityRecordInvalidException` and a contract-invalid event throws `OutboundEventInvalidException`, each with the fake silver, quarantine and quality containers empty and nothing published; the event's `id`, silver path, `record_count` and `quality_ref` are the values later used for the writes and the publish, in `UT/Application/ProcessDatasetCommandHandlerTests.cs` [R3.9]
- [x] T098 [P] [US6] Integration test for the two deterministic defects of this story (moved from T094): a schema-invalid quality record and a contract-invalid outbound event are each dead-lettered immediately with reason `QualityRecordInvalid` and `OutboundEventInvalid` and a JSON detail naming dataset, event id and cause; nothing is written to silver, quarantine or quality and nothing is published; not retried (delivery count stays 1); the `dead_letters_by_reason` counter increments, in `IT/Functions/DeterministicDefectRoutingTests.cs` (same file as T094, new cases) [R3.9]
- [x] T064 [P] [US6] `EventIdFactory` tests: the same inbound id gives the same lowercase canonical UUID; different inbound ids differ, in `UT/Application/EventIdFactoryTests.cs` [R3.9, R3.10]
- [x] T065 [P] [US6] Handler tests: silver path is the partition root `{dataset_id}/`; `record_count` equals silver rows (0 allowed); `quality_ref` equals the record URI; `correlation_id` equals the inbound one; no publish when any write fails; no publish for file-level quarantine, in `UT/Application/ProcessDatasetCommandHandlerTests.cs` [R3.9, R3.8]

### Implementation

- [x] T066 [P] [US6] Add `App/Events/DatasetValidatedEvent.cs` and `App/Events/EventIdFactory.cs` (name-based UUID over inbound id plus a fixed purpose string) [R3.9]
- [x] T067 [US6] Add `App/Interfaces/IDatasetValidatedPublisher.cs` and `Infra/Messaging/ServiceBusDatasetValidatedPublisher.cs` and `Dom/Exceptions/OutboundEventInvalidException.cs` (derives from `DeterministicDefectException`, reason `OutboundEventInvalid`); the publisher keeps a last-guard self-validation through `IContractValidator` that throws it, and the handler builds and validates the event in `Prepare` (T069); remove `Infra/Messaging/ServiceBusEventPublisher.cs`, `App/Interfaces/IEventPublisher.cs`, `App/Notifications/DatasetBronzeAvailable*.cs` and their tests (`UT/Application/DatasetBronzeAvailablePublisherTests.cs`) [R3.9]
- [x] T068 [US6] Rename `SERVICEBUS_BRONZE_QUEUE_NAME` to `SERVICEBUS_VALIDATED_QUEUE_NAME` in `Fn/Program.cs` and `Fn/local.settings.json.template`; update any test settings and the quickstart [R3.9]
- [x] T069 [US6] Handler: build and validate the event in `Prepare` before the first write (its id, silver path, `record_count` and `quality_ref` are known by then); publish that event last among the writes, only for `Published` outcomes; extend `IT/ProcessDatasetEndToEndTests.cs` to assert one event per successful run and the T049 correlation assertion on the outbound event [R3.9, R3.8]

**Checkpoint**: brief criterion 1 holds end to end.

---

## Phase 10: User Story 7: Idempotent consume and hash no-op (Priority: P7)

**Goal**: duplicate deliveries and unchanged content do no work; failures stay retryable. [R3.10]
**Independent test**: same event twice; new event with equal hash; lower version after higher.
**Depends on**: US1, US3, US6, US8.

### Tests first

- [x] T070 [P] [US7] `BlobProcessingStateStore` tests: event marker create and lookup; per-source state read with ETag; replace with `If-Match`; a lost race surfaces a conflict the caller can re-read; claim take, re-take by the same event id and take-over of an expired claim; an unexpired claim by another event is reported; nothing is written by a read, in `UT/Infrastructure/BlobProcessingStateStoreTests.cs` [R3.10]
- [x] T071 [P] [US7] Handler tests for the transitions in `data-model.md`: same event id again gives zero writes and zero publishes and completes; new id with a hash equal to the **latest** successful version is a no-op; a hash equal only to an older superseded version is reprocessed (v1=A, v2=B, v3=A); a lower version than latest is a superseded no-op; a hash equal to a version that never succeeded is reprocessed, in `UT/Application/ProcessDatasetCommandHandlerTests.cs` [R3.10]
- [x] T072 [P] [US7] Failure-ordering tests: a failure at silver, quarantine, quality or publish leaves no marker; a failure after publish and before markers re-publishes the same event `id` on redelivery; a newer version removes the stale partitions the earlier version wrote (via the state `partitions` list); the same `(dataset_id, version)` twice gives identical silver, quarantine and quality outputs, ignoring only `quarantined_at` in `reason.json` and `processed_at` in the quality record (compare bytes of every other object), in `UT/Application/IdempotencyOrderingTests.cs` [R3.10, R3.5]
- [x] T073 [P] [US7] Integration test: duplicate delivery of the identical CloudEvent produces one silver write, one publish, and the second message completes (not dead-lettered, not abandoned), in `IT/Functions/IdempotentConsumeTests.cs` [R3.10]
- [x] T096 [P] [US7] Concurrency test: two handlers process versions of the same source key at the same time against an in-memory state store and blob fake that honour ETags (run both interleavings: v2 claims first, and v1 claims first); only the newer version's silver, quarantine and quality output survives; the older run is superseded with no output and its message completes, or the newer one gets `SourceBusy` and succeeds on redelivery; the pointer ends at v2 with no claim; a claim lost between read and write re-reads and re-evaluates, in `UT/Application/ConcurrentVersionsTests.cs` [R3.10, R3.5]
- [x] T099 [P] [US7] Rescheduling test: a `SourceBusy` outcome schedules a copy on the trigger queue `SOURCE_BUSY_RETRY_DELAY_SECONDS` (30) later with the original body and application properties and `source_busy_reschedules` = 1, then completes the original; the original is not abandoned and its delivery count is not used; scheduling happens before completing (a scheduling failure leaves the original uncompleted so it is retried), in `IT/Functions/SourceBusyReschedulingTests.cs` [R3.10]
- [x] T100 [P] [US7] Exhaustion test: a `SourceBusy` message already carrying `source_busy_reschedules` = `SOURCE_BUSY_MAX_RESCHEDULES` (10) is dead-lettered with reason `SourceBusyExhausted` and a JSON detail (dataset, event id, count), increments `dead_letters_by_reason`, and schedules no further copy; a count of 9 still reschedules (boundary), in `IT/Functions/SourceBusyReschedulingTests.cs` [R3.10]
- [x] T101 [P] [US7] Counter-carry-over test: through three consecutive `SourceBusy` outcomes (count absent, 1, 2) each copy carries the previous value plus one, a non-numeric or negative value is treated as the limit and dead-lettered, and no other application property (`traceparent`, `correlation_id`) is lost, in `UT/Application/SourceBusyCounterTests.cs` [R3.10, R3.8]
- [x] T102 [P] [US7] `ProcessingStateSettings` startup tests: `SOURCE_CLAIM_LEASE_SECONDS` must be an integer greater than the `functionTimeout` read from `host.json`; a lease equal to or below it, a non-integer, or a `host.json` without `functionTimeout` fails host start (`ValidateOnStart`), not the first message; `SOURCE_BUSY_RETRY_DELAY_SECONDS` (default 30) and `SOURCE_BUSY_MAX_RESCHEDULES` (default 10) must be integers of at least 1, in `UT/Infrastructure/Configuration/ProcessingStateSettingsTests.cs` [R3.10]

### Implementation

- [x] T074 [US7] Add `App/Interfaces/IProcessingStateStore.cs` and `Infra/Storage/BlobProcessingStateStore.cs` using paths in `contracts/storage-layout.md`, under the `state-write` pipeline; add `TryClaimAsync` (claim settings come from T103) [R3.10]
- [x] T103 [US7] Add `Infra/Configuration/ProcessingStateSettings.cs` (`SOURCE_CLAIM_LEASE_SECONDS` default 300, `SOURCE_BUSY_RETRY_DELAY_SECONDS` default 30, `SOURCE_BUSY_MAX_RESCHEDULES` default 10, all `ValidateOnStart`) with a validator that reads `functionTimeout` from the deployed `host.json` and rejects a lease not greater than it; set `"functionTimeout": "00:04:00"` in `Fn/host.json` (it has none today; keep it below `maxAutoRenewDuration` 00:05:00 and below the 300 s default lease); add the three keys to `Fn/local.settings.json.template` [R3.10]
- [x] T104 [US7] Handle `SourceBusyException` (T075) in `Fn/Functions/ProcessDatasetFunction.cs` with `Infra/Messaging/ServiceBusSourceBusyRescheduler.cs` (port `App/Interfaces/ISourceBusyRescheduler.cs`): read `source_busy_reschedules` (absent = 0); below the limit, `ScheduleMessageAsync` a copy to the trigger queue with the counter + 1 and then `CompleteMessageAsync` the original; at the limit, `DeadLetterMessageAsync` as `SourceBusyExhausted`; increment `dead_letters_by_reason` and a source-busy reschedule counter; give the function app's `ServiceBusClient` a sender for the trigger queue [R3.10]
- [x] T075 [US7] Handler: check event marker, then the source pointer (superseded, unchanged), before reading the source; return `NoOp(cause)`; on a no-op still write the event marker; a lower version, or any claim by another event with a greater version, is `superseded`; an unexpired claim by another event with a lower or equal version throws `SourceBusyException` (new, `Dom/Exceptions/SourceBusyException.cs`; transient, not a deterministic defect; T104 reschedules it) [R3.10]
- [x] T076 [US7] Handler: claim the source key with a conditional write (ETag) after `Prepare` and **before the first write** (a lost race re-reads and re-evaluates; if now superseded, end with no output and complete); after publish write the event marker then replace the pointer with the success record (`version`, `file_hash`, `mapping_version`, `schema_version`, `outcome`, `event_id`, `partitions`, `processed_at`) with `If-Match` and clear the claim; on conflict re-read and, if a higher version now holds the key, log and count it as superseded and complete; pass the previous pointer's partitions to `ISilverWriter` (replaces the empty list from T018) [R3.10, R3.5]
- [x] T077 [US7] Register the state store in `Infra/Configuration/ServiceCollectionExtensions.cs`; map `NoOp` to `CompleteMessageAsync` in `Fn/Functions/ProcessDatasetFunction.cs` (confirm T031 covers every cause) [R3.10]

**Checkpoint**: brief criterion 5 holds; R3.10 acceptance passes.

---

## Phase 11: Polish and cross-cutting

- [x] T078 [P] Extend `Infra/Telemetry/ProcessingMetricsEmitter.cs` and `App/Interfaces/IProcessingMetricsEmitter.cs`: rows in, rows out by destination, quarantine by reason, invariant result per run, no-op by cause, `dead_letters_by_reason` (including the four deterministic reasons) and a source-claim conflict count, duration; rename the remaining "bronze" names on the outbound side, `ProcessingMetrics.BronzePath` in `Dom/ValueObjects/ProcessingMetrics.cs` and its uses; tests in `UT/Infrastructure/ProcessingMetricsEmitterTests.cs` [R3.4, R3.8, R3.9]
- [x] T079 [P] Add spans `dataset.quarantine.write`, `dataset.quality.write`, `dataset.state.write` around the new writes in the handler (names per constitution IX) [R3.2, R3.9, R3.10]
- [x] T080 [P] Write `specs/003-silver-quarantine-quality/handoff.md` listing items for other owners: `dataset-validated` queue and settings registry entries (`SERVICEBUS_VALIDATED_QUEUE_NAME`, `FUTURE_TIMESTAMP_TOLERANCE_MINUTES`, `SOURCE_CLAIM_LEASE_SECONDS`), registry fields `expected_frequency_minutes` and `earliest_timestamp`, registering `_quality`/`_state` layouts and the quality schema, the ADR draft (research Appendix A), lifecycle rule for `_state/events/`, ADR 0006 re-drive vs hash no-op, an **alert rule** on dead-letters with reason `InvariantViolation`, `QuarantineRecordInvalid`, `QualityRecordInvalid`, `OutboundEventInvalid` or `SourceBusyExhausted` (spec FR-009, FR-023, FR-029, FR-039, FR-036b; this service only emits the `dead_letters_by_reason` counter); a note that `maxDeliveryCount` for `raw-energy-events` is declared in the workspace root `servicebus-emulator/config.json` (10 today) and asserted by the root `scripts/verify-queue-topology.py` (ceiling 10), and that rescheduling a `SourceBusy` message (T104) keeps it from consuming delivery attempts; registry entries also for `SOURCE_BUSY_RETRY_DELAY_SECONDS` and `SOURCE_BUSY_MAX_RESCHEDULES`; the `functionTimeout` set in `host.json` (T103), and the one-time emptying of the `silver` container before the first run with the new layout; reference T085's amendment request [R3.9, R3.10, R3.4, R3.5]
- [x] T081 [P] Update `AGENTS.md` section 2 structure notes and section 4 conventions (outcome-based failure routing, state under `silver/_state`, no Table Storage) [R3.*]
- [x] T082 Run `dotnet format DatasetProcessingFunction.slnx` then `--verify-no-changes`, a Release build with warnings as errors, and both test projects; confirm Domain and Application coverage ≥ 80% [R3.*]
- [x] T083 Walk the scenario table in `quickstart.md` and tick each row against a passing test; list any row without one [R3.*]
- [x] T084 PR description: call out the behaviour change for blank numeric cells (research D7; the quality record counts them per column), the `FUTURE_TIMESTAMP_TOLERANCE_MINUTES` setting (default 0), the added FR-036a, the immediate dead-lettering of `InvariantViolation`, `QuarantineRecordInvalid`, `QualityRecordInvalid` and `OutboundEventInvalid`, the source claim and `SourceBusy` retry (FR-036b, `SOURCE_CLAIM_LEASE_SECONDS`), and that the `silver` container is emptied once before the first run with the new layout because silver is rebuilt from bronze [R3.4, R3.5, R3.10]
- [x] T093 **Manual verification on the local emulator stack, from a clean start.** Run `docker compose down -v`, then `docker compose up` (root `docker-compose.yml`, not edited); seed with `node scripts/seed-azurite.js`; process **one site with two files** following `quickstart.md` (end-to-end section): one valid file and one file with known invalid rows, so that quarantine is shown on real storage; the full scenario set is proven by the automated tests, this run proves the wiring. Record in `specs/003-silver-quarantine-quality/verification.md`, with commands and output: SC-010 (the wiring: data-date partitions, `silver/_quality/` record, the `quarantine/` bundle with `reason.json` and `rows.csv` for the invalid file, the `dataset-validated` event on the queue, empty dead-letter sub-queue, a re-run of the same message changing nothing) and SC-008 (one trace joined to the producer's `traceparent`, every log line carrying the `correlation_id`; note where it was observed, console or Application Insights, and how long it took). The clean start also satisfies the one-time silver emptying. A result that cannot be observed is recorded as not verified, not as passed [R3.*] Result (see `verification.md`, #69): SC-010 verified; SC-008 partly verified (trace propagation, one trace per message, correlation id on the request span); log lines with the correlation id in the backend and the 5 minute visibility time are not verified because `Program.cs` registers no OpenTelemetry log exporter (follow-up).

---

## Dependencies and execution order

```text
T085 (ADR 0001 hand-off) ─┐
Phase 1 Setup ─► Phase 2 Foundational ─┴─► US1 (R3.5) ─┬─► US2 (R3.2) ─► US3 (R3.3) ─► US4 (R3.4) ─┐
                                                        │                                            ├─► US8 quality ─► US6 (R3.9) ─► US7 (R3.10) ─► Polish ─► T093
                                                        └─► US5 (R3.8) ────────────────────────────┘
```

- **T085 is first and US1 depends on it** (together with Foundational).
- US1 needs Foundational and T085. US2 needs Foundational (T008). US3 needs US2. US4 needs US1, US2, US3; inside US4, T042 follows T023, T087 (aggregate) follows T038/T042, T095 follows T087 and T023, T089 follows T088.
- T092 (blank-cell counts) needs T043 and T059. T090 needs T023.
- T093 (manual emulator verification) is last: it needs every story merged.
- US5 needs Foundational (T006) and can run beside US2–US4; T050 needs US2, T053 touches the handler so serialise it with T045.
- US8 (priority P8) is built **before** US6 (P6) because `quality_ref` points at it; US8 needs US1 and US4.
- T098 needs T062 and T067; T097 needs T062 and T066; T096 needs T074 to T076; T102 and T103 come before T074; T104 needs T075, T095 and T103; T099–T101 need T104. US6 needs US5 and US8. US7 needs US1, US3, US6 and US8 (T076 replaces T018's empty `previousPartitions`).
- The spec's priority order is kept in the phase numbering of stories; the build order above is the dependency order.

## Parallel opportunities

- Phase 1/2: T002, T003, T005, T007, T009, T010 in parallel; T004, T006, T008 follow their tests.
- US1 tests T011–T014 together; T015 alongside T016.
- US2 T020, T021, T025 together; US5 tests T047–T050 together once Foundational is done.
- US4 tests T033–T037, T086, T088, T094 together; T038, T039, T041, T042 together.
- US8 tests T055–T058, T091 together; T059 with T060.
- US7 tests T070–T073, T096, T099–T102 together; US6 tests T063–T065, T097, T098 together.
- After US4: one agent on US5, another on US8.

## Implementation strategy

0. **First action: T085**, the Contract Owner hand-off. Nothing in US1 starts without it.
1. **MVP = Setup + Foundational + US1.** It removes the silent-overwrite data loss (R3.5) and is shippable alone; until it lands, process only one file per category.
2. **Increment 2 = US2 + US3 + US4**: the quarantine layer, corrected routing and row-level rejection (R3.2, R3.3, R3.4). Ship together; US3 alone would quarantine without row-level handling, and none of it runs on real data until Increment 3 (US8) is merged because the quality record is missing before then.
3. **Increment 3 = US5 + US8 + US6**: trace, quality, outbound event (R3.8, R3.9).
4. **Increment 4 = US7**: idempotency and hash no-op (R3.10), then Polish.
5. Each increment ends green on all gates and with its checkpoint demonstrated. Do not start the next while a checkpoint is red.

## Notes

- Tests are written first and must fail before the implementation task of the same story.
- A task that touches `ProcessDatasetCommandHandler.cs` is not [P] with another that does.
- Commit per task or per logical group; Conventional Commits.
- Gap detection (brief FR-15..18) is spec 004 and appears nowhere in this list.
