# Implementation Plan: Application Logs Reach the Monitoring Backend

**Branch**: `004-app-logs-export` | **Date**: 2026-12-31 | **Spec**: [spec.md](spec.md)
**Input**: Feature specification from `/specs/004-app-logs-export/spec.md`

## Summary

Spec 003 SC-008 is unmet because `Program.cs` registers the Azure Monitor exporter for traces and metrics only. The OpenTelemetry
logging provider is already added with `IncludeScopes = true`, so log records (with the `CorrelationId`, `EventId`, `MessageId`
scopes) are created and then dropped. This plan moves the telemetry wiring out of the top-level statements of `Program.cs` into one
testable extension method, adds the Azure Monitor **log** exporter behind the same connection-string guard, adds a small span
processor that copies `correlation_id` from the request span to every child span, and proves both with in-memory exporters. A final
task re-runs the SC-008 check against a real Application Insights resource and records the measured send-to-visible time.

No new production package, no infrastructure change, no contract change.

## Technical Context

**Language/Version**: .NET 10 (LTS), Azure Functions v4 isolated worker (existing)
**Primary Dependencies** (already referenced): `Azure.Monitor.OpenTelemetry.Exporter` 1.9.0 (provides `AddAzureMonitorLogExporter`),
`OpenTelemetry.Extensions.Hosting` 1.19.1 (provides `WithLogging`), `Microsoft.Azure.Functions.Worker.OpenTelemetry` 1.2.0.
**New (test-only)**: `OpenTelemetry.Exporter.InMemory` matching the 1.19.x line, in `tests/DatasetProcessingFunction.IntegrationTests`.
**Storage**: N/A
**Testing**: xUnit + FluentAssertions; in-memory OpenTelemetry exporters, no Azure, no Docker (integration project, mocked infra).
**Target Platform**: Azure Functions (Premium/Container Apps per existing infra); local `func start` with emulators.
**Project Type**: Existing multi-project service (Functions host, Application, Domain, Infrastructure).
**Performance Goals**: Log lines visible in Application Insights within 5 minutes of send (SC-008 of spec 003, spec 004 FR-004).
**Constraints**: Export failure or slowness must never change message routing (FR-008); no export when the connection string is empty (FR-007); no
duplicate log records; no `ConsoleExporter`; no Azure Monitor AspNetCore distro; `TreatWarningsAsErrors` is on.
**Scale/Scope**: Message rates are low (a handful per run); log volume is dominated by per-message Information/Debug lines.
**OpenTelemetry Exporter**: Azure Monitor (`Azure.Monitor.OpenTelemetry.Exporter`) for traces, metrics and now logs; no OTLP.
**CI/CD Platform**: GitHub Actions (existing, unchanged). The staging-slot deploy failure is a separate, out-of-scope follow-up.

## Constitution Check

*GATE: passes before Phase 0 and again after Phase 1 design.*

Platform constitution (`platform-constitution.md`):

| Principle | How this plan satisfies it |
| :--- | :--- |
| 10. Traceable end to end: `correlation_id` and `traceparent` everywhere | This feature closes the gap: logs reach the backend with `correlation_id` and the same trace id; child spans gain `correlation_id`. |
| Work only within the current milestone; no unplanned contract targets | Pure observability fix on an existing milestone; no contract, queue, schema or storage change. |
| Vendored contracts untouched | No schema or envelope shape changes (`contracts/` here is only the telemetry attribute contract, internal to this spec). |

Service constitution:

| Principle | Status |
| :--- | :--- |
| V Observability & Reliability: OTel, `ILogger<T>`, App Insights sink, `telemetryMode: OpenTelemetry` | Satisfied; `host.json` already has it. `OTEL_SERVICE_NAME` already in Bicep (`function-app.bicep`). |
| VII Test-First | Tests (in-memory exporters) are written first and fail before the wiring changes. |
| VIII Startup (`FunctionsApplication.CreateBuilder`, remove App Insights `Warning+` rule) | Unchanged; the filter-removal block stays. |
| IX OTel standard: `UseFunctionsWorkerDefaults`, `IncludeScopes = true`, no ConsoleExporter, no AspNetCore distro, no `AddApplicationInsightsTelemetryWorkerService` | All kept. See Complexity Tracking for the one deviation from the *illustrative* `UseAzureMonitorExporter()` pattern. |
| Layering (AGENTS.md): Program.cs only wires DI | Wiring moves to a Functions-project extension method; no business logic added to `Program.cs` or the Function class. |

**OTel gates (template checklist)**
- [x] `host.json` includes `"telemetryMode": "OpenTelemetry"`
- [x] `Microsoft.Azure.Functions.Worker.OpenTelemetry` already referenced
- [x] `OTEL_SERVICE_NAME` defined in Bicep (`infrastructure/modules/function-app.bicep`)
- [x] `UseFunctionsWorkerDefaults()` kept; per-signal exporters used (see Complexity Tracking)
- [x] `ConsoleExporter` absent; `AddApplicationInsightsTelemetryWorkerService` absent

**CI/CD gates**: unchanged by this feature (no pipeline, no Bicep change, so no what-if needed).

**Result**: PASS, one justified deviation recorded below.

## Project Structure

### Documentation (this feature)

```text
specs/004-app-logs-export/
├── plan.md
├── research.md
├── data-model.md
├── quickstart.md
├── contracts/
│   └── telemetry-attributes.md
├── checklists/requirements.md
└── tasks.md             # /speckit.tasks (not created here)
```

### Source Code (repository root)

```text
src/DatasetProcessingFunction/
├── Program.cs                                  # calls AddProcessingTelemetry(); inline OTel block removed
└── Telemetry/
    ├── TelemetryRegistration.cs                # NEW: AddProcessingTelemetry(builder/services, config): traces, metrics, logs, guard
    └── CorrelationIdSpanProcessor.cs           # NEW: copies correlation_id from parent span onto each child span

tests/DatasetProcessingFunction.IntegrationTests/
└── Telemetry/
    ├── LogExportTests.cs                       # NEW: scopes -> exported log record; no cross-message leakage; no duplicates
    ├── SpanCorrelationTests.cs                 # NEW: every child span carries correlation_id
    └── TelemetryGuardTests.cs                  # NEW: no connection string => no Azure exporter, no error; unreachable backend does not throw

specs/003-silver-quarantine-quality/verification.md   # UPDATED at the end: SC-008 re-run record
AGENTS.md / CLAUDE.md                                  # one line each about log export (T-doc task)
```

**Structure Decision**: keep the existing four-project layout. The wiring lives in the Functions host project (the only place that already
references the exporter package and the OpenTelemetry hosting package), so Infrastructure gains no new package. Tests go in the integration
project, which already references the host project.

## Complexity Tracking

| Deviation | Why needed | Simpler alternative rejected because |
| :--- | :--- | :--- |
| Per-signal exporters (`AddAzureMonitorTraceExporter`, `...MetricExporter`, now `...LogExporter`) instead of the constitution's illustrative `.UseAzureMonitorExporter()` | Already the shipped pattern; it keeps the "empty connection string = no exporter" guard explicit and avoids the extra live-metrics/standard-metrics/sampling behaviour `UseAzureMonitorExporter` turns on. | Switching to `UseAzureMonitorExporter()` is a larger behaviour change (sampling defaults, extra telemetry, cost) than the bug warrants. The constitution's required outcome (Azure Monitor exporter as sink, `UseFunctionsWorkerDefaults`) is met. |
