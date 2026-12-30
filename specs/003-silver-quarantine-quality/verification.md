# Spec 003: manual verification on the local emulator stack (T093)

Dates: 2026-12-28 (SC-010 runs) and 2026-12-29 (re-run, third file and SC-008 runs). Run by: the owner. Written from the owner's screenshots and pasted console output; Claude did not run any step.
Each item is marked **Verified** (observed) or **Not verified** (not observed yet, or only partly).
Per T093, a result that cannot be observed is recorded as not verified, not as passed.

## Setup

| Item | Value |
| :--- | :--- |
| Commit under test | `processing_func` main at `7a204a5` (P003-POLISH squash); root repo after PR #44 |
| Clean start | `docker compose down -v` from the repo root, then only the infrastructure services: `docker compose up azurite sql-edge servicebus-emulator storage-init` (the full `docker compose up` was not used, so the containerised `ingestion-func` and `processing-func` did not run and compete for `raw-energy-events`). Confirmed command, run from `C:\codenomalia-platform`: `docker compose up azurite sql-edge servicebus-emulator storage-init`. |
| Seeding | `node scripts/seed-azurite.js` from `services/processing-func`; `storage-init` created `bronze`, `silver`, `quarantine`, `schema-registry` and uploaded `PVDAQ-v1.json`. The sample file is `scripts/fixtures/pvdaq-9068-sample.csv` (3 rows, 757 bytes). |
| Function host | `func start` in `services/processing-func/src/DatasetProcessingFunction`, local settings pointing only at emulators (Service Bus emulator connection string, `UseDevelopmentStorage=true` for the three storage settings, `SERVICEBUS_VALIDATED_QUEUE_NAME=dataset-validated`). No real Azure resource was used. |
| Monitoring backend | None. `APPLICATIONINSIGHTS_CONNECTION_STRING` is empty; the console of `func start` is the only place telemetry can be observed. |
| Data | One site (9068), two files: `valid.csv` (the 3-row fixture) and `invalid.csv` (header plus 4 rows: 2 good, 1 bad timestamp, 1 non-numeric value). Both are small synthetic files; nothing real was processed. |
| Sender | A corrected copy of `scripts/send-test-message` kept outside the repo (see Findings). It sends contract-valid `solar.pvdaq.dataset.available.v1` events with the real size and SHA-256 of each file. |

## Commands

```powershell
# send events (scratch helper, scratchpad\t093)
dotnet run -- purge-dlq     # once, to clear the dead letter from the outdated helper (Finding 1)
az storage blob upload --connection-string "UseDevelopmentStorage=true" --container-name bronze --name "source=pvdaq/dataset=9068_ac_power_data_invalid_rows/ingestion_date=2026-12-28/9068_ac_power_data_invalid_rows_v1.csv" --file invalid.csv --overwrite
dotnet run -- a             # valid file
dotnet run -- b             # file with invalid rows
dotnet run -- dlq           # peek raw-energy-events dead letters
dotnet run -- peek          # peek the dataset-validated queue
dotnet run -- a             # re-run: same file bytes, new event id (hash no-op check)
dotnet run -- c             # third file (valid2.csv, 3 rows on 2024-01-03); upload it to bronze first with az storage blob upload
dotnet run -- peek          # full body of the dataset-validated event
dotnet run -- a             # re-run again; the following peek still shows 1 message
dotnet run -- d             # SC-008 run: new dataset id each time, uploads valid2.csv itself, sends the event
```

Output of the re-run send, as printed:

```
Sent 'a' to 'raw-energy-events': event id 35b1a717-317b-4afe-8e12-79e0c43f838f, size 757, sha256 c31888d3dc2074f872a5ed37cd91caaa76b97406dc0981d2726012e16114dd1c
traceparent : 00-a9bb20ff6f864b448f4d68059d91e129-fa059f93dcf54a1c-01
correlation : 4f422263-45d2-493e-a763-706393497811
```

(Ids read from a screenshot of the console.)

## SC-010: the wiring

| Check | Result | Evidence |
| :--- | :--- | :--- |
| Data-date partitions in silver | **Verified** | `silver/9068_ac_power_data_20240101_20250430/2024-01-01/b618621ff7a89269.parquet` and `silver/9068_ac_power_data_invalid_rows/2024-01-02/3ff79a24ad6c57ce.parquet`, both written 2026-12-28 2:25 PM. The invalid file's good rows landed in the `2024-01-02` partition; the object name is `{source_object_id}.parquet`. |
| Quarantine bundle for the invalid file | **Verified** | `quarantine/9068_ac_power_data_invalid_rows/3ff79a24ad6c57ce/v1/` holds `reason.json` and `rows.csv`. `reason.json`: `scope` row, `reason_code` `SCHEMA_VALIDATION_FAILED`, `record_count` 2, `rows` with `TIMESTAMP_UNPARSEABLE` (`measured_on`, `not-a-timestamp`) and `TYPE_MISMATCH` (`inverter_module_1.1_ac_power_(kw)_inv_150135`, `abc`), `correlation_id`, `traceparent`, `source` block, `data_path` to `rows.csv`. `row_index` is 0-based (1, 2); the detail text counts 1-based data rows (2, 3). |
| `rows.csv` content | **Verified** | Header plus the 2 bad rows with two added columns: `not-a-timestamp` row with `_row_index` 1 and `_reason_code` `TIMESTAMP_UNPARSEABLE`; the `abc` row with `_row_index` 2 and `TYPE_MISMATCH`. Matches `reason.json`. |
| Quality record in `silver/_quality/` | **Verified** | Valid file (`9068_ac_power_data_20240101_20250430_v1.json`): `outcome` silver, `counts` source 3 / silver 3 / quarantine 0, partition `2024-01-01`, observed range 08:00 to 08:30Z, series frequency inferred 15 min, completeness 1, `blank_cells_as_null` 0, `correlation_id` `33a78297-be6b-42b3-8549-188c36f5e78b`. Invalid file (`9068_ac_power_data_invalid_rows_v1.json`): `counts` source 4 / silver 2 / quarantine 2, `quarantine_by_reason` `TIMESTAMP_UNPARSEABLE` 1 and `TYPE_MISMATCH` 1, partition `2024-01-02`, observed range 08:00 to 08:45Z, frequency `undetermined` (only 2 accepted rows, so `completeness_ratio` is null), `correlation_id` `5ee5fb39-3f74-46c5-bcc6-c62cc71cab14`, same as `reason.json`. Counts reconcile (4 = 2 + 2; 3 = 3 + 0). The quality record's `event_id` is the inbound event's id, not the outbound event's. |
| Outbound `dataset-validated` event | **Verified** | `dataset-validated` held 2 messages: `57b60357-7344-59e4-be0e-eeb19732d71f` (2026-12-28T13:25:27.5Z) and `6a7b0f54-b8b3-5eeb-8a32-c75c54d145bd` (13:25:32.9Z). Both `type` `solar.pvdaq.dataset.validated.v1`, `dataschema` `https://github.com/jorgevr/anomalIA-app/contracts/dataset-validated.v1.json`, `source` `/dataset-processing/pvdaq`. The second carries `correlation_id` `5ee5fb39-3f74-46…`, the same as `reason.json`. The peek output was truncated, so the remaining fields were not inspected. |
| Dead-letter sub-queue empty | **Verified** | `dotnet run -- dlq` printed `0 message(s) in raw-energy-events (dead-letter)` after the first two sends, and again after the third file (`c`) and the re-runs. |
| Full outbound event body (third run, `c`) | **Verified** | Event `6660454e-fec3-52cb-8fe7-e7d5339d5804`, enqueued 2026-12-29T12:51:30.945Z: `specversion` 1.0, `type` `solar.pvdaq.dataset.validated.v1`, `source` `/dataset-processing/pvdaq`, `datacontenttype` application/json, `dataschema` `https://github.com/jorgevr/anomalIA-app/contracts/dataset-validated.v1.json`, `source_vendor` PVDAQ, `schema_version` v1, `correlation_id` `b3adc8cb-1450-46c8-b89c-f3bdbfce5640`, `traceparent` `00-0eee60d6522546fcb3cde09f578fb6dd-0daeefc73a8636cf-01`, `data` with `dataset_id` `9068_ac_power_data_second_valid`, `record_count` 3, `silver_path` (`silver/9068_ac_power_data_second_valid/`) and `quality_ref` (`silver/_quality/9068_ac_power_data_second_valid/31656107f15aa158/v1.json`). The silver blob is `silver/9068_ac_power_data_second_valid/2024-01-03/31656107f15aa158.parquet` (written 12/29/2026 1:51 PM local), so `quality_ref` and the silver object share one `source_object_id`. The `time` field serialises `+00:00` as `+00:00` (valid JSON). Not compared field by field against the contract schema in this run. |
| Re-run of the same content changes nothing | **Verified** (see conclusive check at the end of this row) | Two re-runs of the valid file were sent (new event ids, same bytes): `35b1a717-317b-4afe-8e12-79e0c43f838f` and a second one (marker `9043bb16-888b-4d27-8f56-7d921b266c4d`, console sequence 5, 35 ms, completed). Observed: dead-letter queue 0; `silver/9068_ac_power_data_20240101_20250430/2024-01-01/b618621ff7a89269.parquet` and `silver/_quality/9068_ac_power_data_20240101_20250430/b618621ff7a89269/v1.json` both still Last Modified 12/28/2026 2:25 PM (unchanged); `silver/_state/events/` has one marker per event id, including the two re-run ids (2:41 PM and 2:56 PM local), next to the originals `e3b6c74f-…` and `58a11360-…` (2:25 PM). Not conclusive: the `dataset-validated` queue showed 0 messages by the time it was checked, but that queue has a 1 hour message TTL (`servicebus-emulator/config.json`, no dead-lettering on expiry), so the original 2 events had expired and the count proves nothing about the re-runs. The log line naming the no-op cause was not seen (see SC-008: no application log lines reach the console). **Conclusive check (2026-12-29):** with `dataset-validated` holding only the one event from `c`, the valid file `a` was re-sent as event `0bdedaed-1827-43b2-ad4f-360784c72025` (correlation `8b54814b-80d4-42a4-9f7b-dd6866dd3d99`); the following peek still showed exactly 1 message, the same id `6660454e…` at sequence 3, and the dead-letter queue stayed at 0. The re-run republished nothing. |

## SC-008: trace and correlation id

| Check | Result | Notes |
| :--- | :--- | :--- |
| Trace id propagated from the producer | **Verified** (artifacts and backend) | Run `c`: sender `traceparent` `00-0eee60d6522546fcb3cde09f578fb6dd-5fc1381e05b74c03-01`; outbound event `traceparent` `00-0eee60d6522546fcb3cde09f578fb6dd-0daeefc73a8636cf-01` (same trace id, different span id). Application Insights (throwaway resource, connection string only in the gitignored `local.settings.json`): run `d` (new dataset `9068_ac_power_data_runbb4ee0dd`, event `11b42cde-ca10-4766-86f0-fc5436c78c98`) sent `traceparent` `00-912c6333887d41efaef6f635ede76d22-1eb24d41a01f4c9d-01`; the backend holds one trace with `operation_Id` `912c6333887d41efaef6f635ede76d22`. The earlier no-op re-run (`c`, trace `8e919d674c564d53aabd758ac94f93fd`) joined its producer trace the same way. |
| One trace per message | **Verified** | For run `d` the single trace has the `dataset.process` request plus dependency spans `dataset.adls.read`, `dataset.csv.parse` (record_count 3), `dataset.validation.run` (pass 3, fail 0), `dataset.transform` (partition_count 1), `dataset.state.write`, `dataset.silver.write`, `dataset.quality.write`, `dataset.validated.publish`, `dataset.state.write`. |
| `correlation_id` on the trace | **Verified** (request span only) | `dataset.process` carries `correlation_id` `b9e6512f-d647-40bc-b920-216760287c4d` (the sender's value), `dataset_id` and `vendor_id`. The child dependency spans carry `dataset_id` and span-specific attributes but not `correlation_id`; they are tied to the message by the trace id. |
| Every log line for the message carries `correlation_id` | **Not verified: no log lines reached the backend** | The query by trace id and by correlation id returned only `request` and `dependency` rows, no `traces` rows, for a full (non-no-op) run. `Program.cs` registers the Azure Monitor exporter for tracing and metrics only (`AddAzureMonitorTraceExporter`, `AddAzureMonitorMetricExporter`) and adds the OpenTelemetry logging provider with `IncludeScopes = true`, but no log exporter is registered, so application log records, and the `CorrelationId` scope on them, are never exported. Finding 4 below. |
| Where observed and how long it took | Console of `func start` and Application Insights (throwaway resource) | Spans were queryable in Application Insights; the exact delay between send and first visible row was not measured (the run `d` trace started 2026-12-29T21:56:33Z and the query was run afterwards), so the 5-minute criterion is **Not verified** as a measured value. |

## Findings

1. **`scripts/send-test-message` is out of date.** It sends `type` `solar.pvdaq.dataset.available` and omits `dataschema`. The current contract (`contracts/dataset-available.v1.json`, ADR 0002) requires `solar.pvdaq.dataset.available.v1` and `dataschema`. The first run with it was dead-lettered as `UnrecognizedEventType` (`expected_type` `solar.pvdaq.dataset.available.v1`), which is the service behaving correctly. The dead letter was removed with `purge-dlq` before the runs above. Follow-up: update the helper in `processing_func` (separate PR).
2. **Only the infrastructure containers were started**, not the full compose stack, to avoid a second consumer on `raw-energy-events` and the ingestion function pulling data.
4. **SC-008 gap: log records are never exported.** Spans and metrics reach Application Insights, application logs do not (no OpenTelemetry log exporter configured in `Program.cs`), so "every log line carries the correlation id, visible in the monitoring backend" cannot be met today. Follow-up for a spec 003 amendment or a new task: add the Azure Monitor log exporter (`.WithLogging(...)`) and re-run this check.
3. The sample message's `file_size` and `file_hash` in the old helper did not describe the 3-row fixture; the corrected helper computes them from the file.

## Open points and follow-ups

- **SC-008 is partly verified.** Trace propagation, one trace per message and the correlation id on the request span are verified. Log lines carrying the correlation id in the backend, and the 5 minute visibility time, are not (Finding 4). Needs a log exporter in `Program.cs` (spec amendment or new task) and a re-run.
- Update `scripts/send-test-message` to the current contract (Finding 1).
- Optional: measure the 5 minute criterion (note the send time and the first visible row).
- Cleanup done by the owner after the run: empty the silver container, remove the Application Insights connection string from `local.settings.json`, delete the throwaway Application Insights resource group.
