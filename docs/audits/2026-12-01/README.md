# InviteMe wedding lifecycle audit — 2026-12-01

Two high-priority defects were reproduced against real PostgreSQL: import shrink can erase an actual arrival; concurrent reception table creation can exceed shared table quota. Production logic was not changed. Four new integration tests were added: two failing regressions, one passing multi-reception lifecycle simulation and one passing full-commercial-quota RSVP test.

## Results

- 30 requested acceptance scenario families documented; four unsupported product-family blockers: completion mutations (SC19), mixed completed/upcoming receptions (SC20), completion races (SC28), consolidated RSVP (SC29).
- 735 distinct automated cases discovered; 735 executed; 733 latest PASS; 2 latest FAIL; 0 skipped/not executed. These are framework cases, not a claim that every branch of all 30 families passed.
- Initial realtime pointer timeout passed on isolated retry and remains documented as an intermittent failure.
- Backend/API/DB evidence only. Frontend E2E, offline recovery, live providers/payments and unsupported lifecycle features remain unverified.

## Deliverables

1. [System inventory](01-system-inventory.md) — modules, API/services, data, actors and side effects.
2. [Wedding lifecycle](02-wedding-lifecycle.md) — actual workflow, Mermaid diagrams, independent counts and delivery boundaries.
3. [Business rules](03-business-rules.md) — source-backed invariants, concurrency and state transitions.
4. [Test matrix](04-test-matrix.md) — SC01–SC30, explicit uncovered variants and per-method executed evidence.
5. [Test results](05-test-results.md) — actual commands, TRX counts, failure output and coverage limits.
6. [Business gaps](06-business-gaps.md) — undefined policies and alternatives requiring product decisions.
7. [Fix plan](07-fix-plan.md) — ranked findings, reproduction, causes, dependencies and proposed fixes.
8. [End-to-end simulation](08-end-to-end-simulation.md) — step-by-step HTTP/database assertions and injected failures.

[Line-numbered endpoint and implementation index](source-evidence-index.md).

## Recommended next actions

Fix actual-arrival preservation in import first, then move manual table quota enforcement inside the wedding transaction lock. Keep both real PostgreSQL regression tests. Decide reception completion/reopen and post-event policies before implementing them. Obtain frontend source and sandbox provider contracts for the remaining E2E/restart/network cases.

Raw test logs, TRX, CSV, JSON and audit helper scripts are outside the repository at `C:/Users/Admin/.codex/artifacts/InviteMe/2026-12-01/lifecycle-audit`. The bundled archive includes reports, new test source and evidence, excluding build outputs. The repository documentation location follows the explicit request for repository audit documents.
