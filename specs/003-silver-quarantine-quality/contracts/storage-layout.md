# Storage layout (at-rest contract proposed by spec 003)

Status: **proposed**. These layouts are produced by this service. Anything a second service will read (the silver
partitions, the quality record) should be registered by the Contract Owner in `docs/contracts.md`; until then they are
local to this repo. Vendored message and record contracts are **not** redefined here, only referenced.

| Container | Path | Content | Written | R |
| :--- | :--- | :--- | :--- | :--- |
| `silver` | `{dataset_id}/{yyyy-MM-dd}/{source_object_id}.parquet` | canonical telemetry for one source and one UTC data date | overwrite | R3.5 |
| `silver` | `_quality/{dataset_id}/{source_object_id}/v{version}.json` | quality record | overwrite | R3.9 |
| `silver` | `_state/events/{event_id}.json` | event processed marker | create, after success | R3.10 |
| `silver` | `_state/sources/{dataset_id}/{source_object_id}.json` | latest successful version per source key, plus an optional `claim` `{event_id, version, expires_at}` taken before the first write and cleared by the success write (FR-036b) | replace with ETag condition (claim and success are both conditional) | R3.10 |
| `quarantine` | `{dataset_id}/{source_object_id}/v{version}/reason.json` | `quarantine-record.v1` | overwrite | R3.2 |
| `quarantine` | `{dataset_id}/{source_object_id}/v{version}/rows.csv` | rejected rows verbatim + `_row_index`, `_reason_code` | overwrite | R3.4 |
| `quarantine` | `{dataset_id}/{source_object_id}/v{version}/source.csv` | whole source file, file-level scope only | overwrite | R3.2 |

## Rules

1. `source_object_id` is the first 16 lowercase hex characters of SHA-256 over the UTF-8 bytes of `data.source_url` as received. [R3.5]
2. Underscore-prefixed top-level prefixes (`_quality`, `_state`) are not telemetry; readers of `{dataset_id}/*/*.parquet` never see them. [R3.9, R3.10]
3. Silver for a re-run replaces only the same `source_object_id` files for the same dates; partitions the previous version of the same source wrote and the new one does not are deleted, using the `partitions` list from the source state. [R3.5]
4. A quarantine prefix is deleted and rewritten as a unit when its version is reprocessed. [R3.2]
5. State markers are written after the outbound event and never before; a failed run leaves none. [R3.10]
6. `data.silver_path` in the outbound event is the blob URI of `silver/{dataset_id}/` (partition root); `data.quality_ref` is the blob URI of the quality record. [R3.9]
7. Nothing here uses rename or directory operations (ADR 0005); publication is signalled by the event only. [R3.9]

## Vendored contracts used as-is (unchanged, owned by the Contract Owner)

- `schemas/contracts/dataset-available.v1.json`: inbound, validated since R3.7.
- `schemas/contracts/dataset-validated.v1.json`: outbound, includes the optional `data.quality_ref`. [R3.9]
- `schemas/contracts/quarantine-record.v1.json`: every `reason.json`. [R3.2]
