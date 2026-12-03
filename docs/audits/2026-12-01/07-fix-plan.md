# Ranked defects and fix plan

No production logic was changed. The new regression tests deliberately assert the invariant, rather than encoding defective behavior as a passing test. Results and failure output are in 05.

## F01 — P1 / high data risk: import shrink erases actual attendance (VERIFIED)

Reproduction: create a four-place guest in an ACTIVE reception with OPTIONAL RSVP check-in policy. Leave participants unnamed and unseated. Check in position 4 without an RSVP. Preview an import UPDATE of expectedPeople=2 at the current guest version; commit the preview with a fresh idempotency key.

EXPECTED: refuse destructive shrink or retain the checked-in place and actual arrival. This follows the audit's distinct-count/historical-record invariant and the implemented archive guard, which refuses archiving guests with actual check-ins. Actual attendance must not silently change through planning edits.

ACTUAL: HTTP 201, updatedGuestCount=1, no warnings/tasks; planning places decrease to 2 and check-ins decrease from 1 to 0. The PostgreSQL-backed assertion expected1/actual0 fails. Existing check-in audit retains a historical trace, but operational actual-arrival statistics lose the row.

Cause: ImportSnapshot protects only participant-linked or seated places, omitting check-ins (`src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningStore.cs:38` (`var protectedPlaces =`)). ApplyImportUpdate deletes unlinked/unseated places in descending position (`src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningImportUpdates.cs:133` (`var removable =`)). The check-in→place FK cascades deletes (`src/InviteMe.Infrastructure/Persistence/Configurations/PlanningCheckInConfiguration.cs:31` (`fk_planning_check_ins_place`)). Counter verification explicitly supports unnamed places; this is reachable through normal HTTP APIs.

Regression: `WeddingLifecycleAuditTests.ImportShrinkMustNotEraseCounterVerifiedActualAttendance`, linked in 05/04. PROPOSED fix: include check-ins in snapshot fingerprints/protected-place counts and exclude them from deletion; revalidate under the existing wedding lock. Return a domain PEOPLE_CONFLICT error when insufficient removable places remain. Preserve explicit audited void/deletion behavior. Add a race regression where arrival happens after preview and before import; the preview should become stale or import should reject. Consider a restrictive FK only after reviewing intentional reception/wedding purge order; do not blindly change cascade semantics.

## F02 — P1 / commercial quota risk: manual tables check quota before serialization (VERIFIED)

IMPLEMENTED source evidence: manual CREATE_TABLE/CREATE_TABLES calls RequireQuotaAsync in PlanningSeatingHandler before entering PlanningSeatingStore.ChangeScopedAsync (`src/InviteMe.Application/Features/Seating/Planning/PlanningSeating.cs:91` (`await plans.RequireQuotaAsync(weddingId`)). The store acquires the wedding lock and verifies reception-local plan version, but does not repeat manual-table quota enforcement (`src/InviteMe.Infrastructure/Persistence/Adapters/PlanningSeatingStore.cs:26` (`public async Task<PlanningSeatingDto> ChangeScopedAsync`)). GenerateAsync does recheck under the lock; the asymmetry matters.

Deterministic reproduction test: `WeddingLifecycleAuditTests.ConcurrentReceptionTablesMustRespectSharedTableQuota`. Configure shared table limit1, create GROOM and BRIDE with empty plans. Hold wedding FOR UPDATE in the fixture, issue both HTTP creates, observe both requests waiting on that DB lock (therefore after quota prechecks), then release. EXPECTED final table count1 and one rejection. ACTUAL: both HTTP200, final table count2; assertion expected1/actual2 fails. Separate reception plan versions prevent a same-plan version conflict from masking the shared quota race. Both real quota reads and persisted DB rows are exercised; there is no mocked quota store.

PROPOSED fix: enforce positive table delta inside ChangeScopedAsync after wedding lock and before adding tables. Keep handler precheck only as optional early feedback. Use real entitlements and cross-reception regression; apply the same lock protocol to all shared quota writers. No product approval needed to preserve an already enforced table-limit invariant, but this audit does not implement it.

## F03 — P2 / verification reliability: realtime pointer timeout under load

The default integration run timed out awaiting the trailing pointer sample at `PlanningRealtimeTests.cs:31`; isolated rerun passed. This is a recorded intermittent test failure, not proof that all realtime behavior is defective or healthy. The broadcaster ticks every34ms using real time; fixture timeout is5s and drag leases use TimeProvider.System. PROPOSED investigation: make timer/lease tests deterministic or diagnose CI scheduling and lease expiry before changing business behavior. Do not merely increase timeout to hide a real lease issue.

## F04 — P2 / contract maintenance: stale README and contact-scope messaging

README describes token endpoints, workers, check-in and gifts as future/unimplemented despite current code/tests. Contact-conflict errors say wedding-wide while filters enforce reception scope (`src/InviteMe.Infrastructure/Persistence/Adapters/GuestPlanningImportUpdates.cs:20` (`private static string ContactConflictMessage`)). PROPOSED fix: update feature inventory/docs and localized errors after confirming intended scope. Keep hashed-token claims accurate: PlanningGuest.InvitationToken is persisted as a reusable token, unlike the older hash helper. At-rest token hardening requires a migration/rendering/delivery design, not a silent audit rewrite.

## Dependency order and acceptance

1. Prevent F01 loss first; inspect affected deployments using check-in audit versus remaining places, without inferring/recreating people automatically. Preserve evidence before remediation.
2. Close F02 transaction boundary and keep its deterministic race regression. Confirm quota behavior across every reception and legacy data.
3. Stabilize F03 and align documentation F04.
4. Product owners decide completion/cutoffs/overrides/snapshot policy/consolidation (06) before implementation. Add state-transition tests only after policy approval.
5. Obtain frontend source and run browser/API E2E using synthetic identities and sandbox providers. Add controlled admission-to-send, provider-outcome and process-restart failure injection; do not claim external exactly-once from lease tests.

The fix plan ranks confirmed data loss above missing features. No automatic selection is made among undefined product policies.
