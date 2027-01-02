# Feature Specification: Application Logs Reach the Monitoring Backend

**Feature Branch**: `004-app-logs-export`  
**Created**: 2026-12-31  
**Status**: Draft  
**Input**: User description: "SC-008: application logs never reach the monitoring backend" (follow-up 1 in `spec-003-followups.md`; closes the gap found during T093 verification of spec 003)

## Background

Spec 003 success criterion SC-008 requires that every log line written while processing a message carries that message's correlation id and is visible in the monitoring backend within 5 minutes. A full, non-no-op verification run on 2026-12-29 showed the backend held the request record and nine dependency records for the trace, with the correlation id on the request and the producer's trace id as the operation id, but **no log records at all**. Application log lines are produced and tagged with the correlation id inside the service, but are discarded before leaving it. As a result SC-008 is not met, and operators cannot read the service's own account of what happened to a message.

A secondary observation: the per-step (child) trace records carry the dataset id but not the correlation id, so they are tied to a message only through the trace id.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Find all log lines for a message by correlation id (Priority: P1)

An on-call operator is investigating a message that was quarantined, dead-lettered or processed unexpectedly. They take the message's correlation id and search the monitoring backend. They expect to see every log line the service wrote while handling that message, alongside the trace of the same run.

**Why this priority**: This is the whole point of SC-008. Without log lines in the backend, the only evidence of what the service decided is the trace shape, which does not explain *why*. Every other story depends on logs arriving.

**Independent Test**: Send one valid message to a deployment (or a throwaway monitoring resource) wired to the monitoring backend, then query the backend by that message's correlation id and by its trace id. The query returns the service's log lines for the message.

**Acceptance Scenarios**:

1. **Given** a message is processed end to end with monitoring configured, **When** the operator searches the backend by the message's correlation id, **Then** every log line written during that message's handling is returned, each carrying that correlation id.
2. **Given** the same run, **When** the operator searches by the trace id (the producer's trace id), **Then** log lines, the request record and the dependency records all appear under the same trace, so the whole run is reconstructable from one identifier.
3. **Given** a message ends in quarantine, a no-op, or a dead-letter, **When** the operator searches by correlation id, **Then** the log lines explaining that outcome (including the reason) are present.
4. **Given** a message is processed, **When** 5 minutes have elapsed since the message was sent, **Then** all of its log lines are visible in the backend.

---

### User Story 2 - Log lines keep their message context (Priority: P1)

An operator filtering logs relies on the identifiers attached to each line: correlation id, event id and message id. If these are lost on the way to the backend, the lines cannot be grouped by message even though they arrive.

**Why this priority**: Logs that arrive without their identifiers do not satisfy SC-008 and cannot be searched by correlation id, so this is part of the same minimum viable fix.

**Independent Test**: Run the service's logging path in an automated test with a capture in place of the real backend. Emit a log line inside a message's context and assert the captured record carries the correlation id, event id and message id.

**Acceptance Scenarios**:

1. **Given** a log line is written while a message is being handled, **When** it is exported, **Then** the exported record carries the correlation id, event id and message id of that message.
2. **Given** two messages are handled one after the other (or concurrently), **When** their log lines are exported, **Then** each line carries only its own message's identifiers, never another message's.
3. **Given** a log line is written outside any message (host start-up, warm-up), **When** it is exported, **Then** it is exported without message identifiers and without error.

---

### User Story 3 - Every trace record is tied to its message (Priority: P2)

An operator looking at an individual step record (read, write, publish) wants to know which message it belongs to without having to join through the trace id first.

**Why this priority**: Nice-to-have for investigation speed; the trace id already ties records together, so the P1 stories deliver value without it.

**Independent Test**: Process one message with monitoring wired to a capture; every recorded step carries the message's correlation id.

**Acceptance Scenarios**:

1. **Given** a message is processed, **When** its trace records are inspected, **Then** the request record and every step record carry the same correlation id.
2. **Given** the correlation id was not supplied by the producer and a fallback was generated, **When** records are inspected, **Then** log lines and trace records carry the same generated value.

---

### User Story 4 - Local and unconfigured runs stay quiet and safe (Priority: P2)

A developer running the service locally, or a deployment where monitoring is intentionally not configured, must not see failures, delays or extra network calls caused by log export.

**Why this priority**: Protects the existing local-development workflow and avoids a regression, but delivers no new operator value on its own.

**Independent Test**: Start the service with no monitoring configuration, process a message, and confirm it completes with the same outcome as before and no export errors in the console.

**Acceptance Scenarios**:

1. **Given** monitoring is not configured, **When** a message is processed, **Then** processing outcome and timing are unchanged and no export errors are reported.
2. **Given** monitoring is configured but the backend is temporarily unreachable, **When** a message is processed, **Then** the message still completes with its normal outcome; log export failure never changes message routing.

---

### Edge Cases

- Log lines written at every level (debug through error) must reach the backend, not only warnings and above, consistent with the existing intent that no level is filtered out for monitoring.
- A log line containing an exception must export the exception details, not only the message text.
- High-volume bursts (a large file producing many log lines) must not block message processing or cause message loss.
- The service is stopped or scaled in right after completing a message; log lines from the final message should still be flushed rather than lost on shutdown.
- A message with a missing or malformed correlation id (fallback generated and warned about): the warning itself and subsequent lines carry the generated id.
- Sensitive content (file contents, connection strings, credentials) must not appear in exported log lines; exporting must not widen what is logged.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: When monitoring is configured, the service MUST deliver every application log line written during message handling to the monitoring backend.
- **FR-002**: Each delivered log line MUST carry the correlation id, event id and message id of the message being handled when it was written.
- **FR-003**: Each delivered log line MUST be linked to the same trace as the request and dependency records for that message, so one trace id retrieves logs, request and dependencies together.
- **FR-004**: Log lines MUST be visible in the monitoring backend within 5 minutes of the message being sent, matching SC-008 of spec 003.
- **FR-005**: Log lines of all severity levels MUST be delivered; no severity-based filtering may be applied between the service and the backend beyond what the service itself configures for its own logging.
- **FR-006**: Log lines carrying an exception MUST include the exception type, message and stack information.
- **FR-007**: Log export MUST be enabled only when monitoring is configured, using the same condition that already enables trace and metric export; when not configured, no export is attempted and no error is raised.
- **FR-008**: A failure or slowdown in log export MUST NOT alter message processing outcomes, routing (complete, dead-letter, retry) or idempotency behaviour.
- **FR-009**: Pending log lines MUST be flushed when the service shuts down normally.
- **FR-010**: The request record and every step record produced for a message MUST carry that message's correlation id.
- **FR-011**: Exported log lines MUST contain no more sensitive data than is already written to the local console today.
- **FR-012**: The behaviour above MUST be covered by automated tests that run without a real monitoring backend and that fail if message identifiers are dropped from exported log lines.
- **FR-013**: The SC-008 verification record for spec 003 MUST be updated (or a second record added) with a fresh run against a real monitoring backend, including the measured time from send to visible.

### Key Entities

- **Log record**: One application log line with severity, message text, optional exception, timestamp, and message identifiers (correlation id, event id, message id) plus its trace linkage.
- **Message context**: The identifiers (correlation id, event id, message id) that apply to everything logged while one message is handled.
- **Trace record**: The request record and per-step records for one message run, tied to the producer's trace id and, after this feature, to the correlation id on every record.
- **Verification record**: The written evidence (query used, results, measured delay) that SC-008 is met.

## Assumptions

- Putting the correlation id on every step record (not only the request record) is in scope. The cost is low and it removes the join through trace id; this resolves the open question raised in the follow-up notes.
- The 5-minute visibility target of spec 003 SC-008 is unchanged; this feature makes it achievable rather than redefining it.
- The monitoring backend and the "configured" condition (a connection setting being present) are the existing ones; no new backend or new configuration setting is introduced.
- Log retention, sampling and cost controls for the monitoring backend are managed outside this feature and are not changed here. Volume impact is expected to be modest at current message rates.
- Existing log content and levels are not redesigned; this feature ensures what is already written reaches the backend. The one exception is SC-007: if a quarantine, no-op or dead-letter path does not already log its outcome and reason, a single line stating them is added to that path, and nothing else about log content changes.
- Follow-up items 2 to 4 of the notes (test-message script, stale documentation line, staging deployment failure) are out of scope.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: For a full, non-no-op run against a real monitoring backend, a query by correlation id returns at least one log line, and 100% of the log lines the service wrote for that message appear.
- **SC-002**: Log lines for a message are visible in the backend within 5 minutes of sending it, measured on at least 3 consecutive runs.
- **SC-003**: A single query by trace id returns log lines, the request record and all dependency records for the run (previously: zero log lines).
- **SC-004**: 100% of exported log lines written inside a message's handling carry that message's correlation id, event id and message id; 0% carry another message's identifiers, verified by an automated test.
- **SC-005**: 100% of trace records (request and steps) for a processed message carry its correlation id.
- **SC-006**: With monitoring unconfigured, or with the backend unreachable, message outcomes and routing are identical to the current behaviour across the existing automated test suite, and no new failures are introduced.
- **SC-007**: Quarantined, no-op and dead-lettered runs each produce at least one log line in the backend stating the outcome and reason, findable by correlation id.
- **SC-008**: The spec 003 verification record shows SC-008 as met, with the measured send-to-visible time recorded.
