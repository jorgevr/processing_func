# Quickstart: verifying spec 003 locally

Commands are the ones AGENTS.md section 3 lists as verified. Nothing here starts the Docker stack.

## Gates (run from the repo root)

```powershell
dotnet restore DatasetProcessingFunction.slnx
dotnet build DatasetProcessingFunction.slnx
dotnet format DatasetProcessingFunction.slnx --verify-no-changes
dotnet test tests/DatasetProcessingFunction.UnitTests/
dotnet test tests/DatasetProcessingFunction.IntegrationTests/   # mocked infrastructure, no Docker
```

## Scenario fixtures to build (test-first, one per R-number)

| Fixture | Proves | R |
| :--- | :--- | :--- |
| rows spanning 2 UTC dates, then re-run | 2 partitions, no change on re-run | R3.5 |
| two different `source_url` files, same `dataset_id` and date | both survive; re-run of one touches only its own | R3.5 |
| v2 of a source that no longer has a date v1 wrote | stale partition removed | R3.5 |
| 23:59:59Z and 00:00:00Z; mixed offsets; out-of-order rows | midnight split, UTC normalisation, order independence | R3.5 |
| unparseable file | exactly one object + valid `reason.json` | R3.2 |
| `reason.json` that would violate the contract | nothing written, dead-letter `QuarantineRecordInvalid`, no retry | R3.2 |
| unknown reason code (for example `UNMAPPED_SCHEMA`); a code breaking the pattern | written unchanged; rejected in `Prepare` | R3.2 |
| envelope bad / unknown type / bad path / unknown schema / 404 | dead-letter, nothing in quarantine | R3.3 |
| empty / header-only / UTF-16 | quarantined, dead-letter queue empty, message completed | R3.3 |
| N rows with K invalid for K=0, 0<K<N, K=N | counts and invariant | R3.4 |
| reconciliation mismatch forced in a test | nothing written, dead-letter `InvariantViolation`, alert counter, no retry, delivery count stays 1 | R3.4 |
| timestamp one minute after processing time, with `FUTURE_TIMESTAMP_TOLERANCE_MINUTES` 0 and 5; value -1 or `abc` | rejected `TIMESTAMP_OUT_OF_RANGE`; accepted at 5; host start fails | R3.4 |
| blank optional numeric cell | null in silver, not rejected | R3.4 |
| blank cells in two of several columns, plus blanks in a quarantined row | per-column `blank_cells_as_null` counts accepted rows only | R3.9 / FR-11, R3.4 |
| identical vs conflicting duplicates | dropped and counted vs all rows `DUPLICATE_CONFLICT` | R3.4 |
| message with known `traceparent` | `dataset.process` trace id equals it; every log line has the correlation id; outbound has the same id | R3.8 |
| property vs envelope `traceparent` | property wins, envelope is fallback | R3.8 |
| successful run | emitted JSON validates against vendored `dataset-validated.v1`; `quality_ref` resolves | R3.9 |
| quality record that fails its schema; outbound event that fails `dataset-validated.v1` | nothing written, dead-letter `QualityRecordInvalid` or `OutboundEventInvalid`, no retry | R3.9 |
| K=N | event with `record_count` 0 | R3.9 |
| any write fails | no event | R3.9 |
| same event twice | one silver write, one publish; second completes | R3.10 |
| new event id, same hash as latest; hash equal only to an older version; lower version after higher | no-op; reprocess; superseded no-op | R3.10 |
| failure after publish, before markers | redelivery re-publishes the same event `id` | R3.10 |
| two handlers process v1 and v2 of one source at once (both interleavings) | only v2 output survives; v1 superseded with no output, or `SourceBusy` then v2 succeeds; pointer ends at v2 with no claim | R3.10, R3.5 |
| `SOURCE_CLAIM_LEASE_SECONDS` not greater than `host.json` `functionTimeout`, or `abc`; `functionTimeout` absent; `SOURCE_BUSY_*` zero or non-numeric | host start fails | R3.10 |
| higher version meets a live claim | original completed, copy scheduled 30 s later with `source_busy_reschedules` 1; the copy rescheduled again carries 2 | R3.10 |
| `SourceBusy` with `source_busy_reschedules` = 10 | dead-letter `SourceBusyExhausted`, alert counter, no new copy | R3.10 |
| regular, irregular, sparse (<3), declared vs inferred series | frequency source, mismatch, completeness | R3.9 / FR-11a |

## End-to-end with the emulators (needs the Docker stack, not started by this plan)

0. Clean start: `docker compose down -v`, then `docker compose up` (root file, not edited). This also satisfies the one-time emptying of `silver` before the first run with the new layout.
1. Copy `local.settings.json.template` to `local.settings.json`; add `QUARANTINE_CONTAINER`, `SERVICEBUS_VALIDATED_QUEUE_NAME`, `FUTURE_TIMESTAMP_TOLERANCE_MINUTES` (default 0), `SOURCE_CLAIM_LEASE_SECONDS` (default 300, greater than `host.json` `functionTimeout`), `SOURCE_BUSY_RETRY_DELAY_SECONDS` (default 30), `SOURCE_BUSY_MAX_RESCHEDULES` (default 10).
2. `node scripts/seed-azurite.js` (extended to create `quarantine`). [R3.2]
3. `cd src/DatasetProcessingFunction; func start`, then send **two** messages for one site: one valid file and one file with known invalid rows (task T093).
4. Inspect `silver/{dataset_id}/{date}/…parquet`, `silver/_quality/…`, the `dataset-validated` queue, and confirm the
   `raw-energy-events` dead-letter sub-queue is empty. For the invalid-rows file also inspect `quarantine/{dataset_id}/{source_object_id}/v{version}/` (`reason.json`, `rows.csv`).
5. Record the results for SC-008 and SC-010 in `verification.md`. The full scenario set is proven by the automated tests above; this run proves the wiring.
