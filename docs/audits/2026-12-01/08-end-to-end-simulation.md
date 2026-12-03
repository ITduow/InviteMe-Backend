# End-to-end simulation and failure injection

## Executed integrated fixture

`tests/InviteMe.IntegrationTests/WeddingLifecycleAuditTests.cs` — `MultiReceptionLifecyclePreservesIndependentCountsAndActualAttendance`. Real HTTP handlers and disposable migrated PostgreSQL17; hosted delivery/reminder/cleanup workers disabled. Exact run evidence/stdout in 05 and raw TRX. This simulation passed in the first isolated audit run.

| Step | Initial state | Action / response | Database assertions | Observable effects / limits |
|---|---|---|---|---|
| 1 | Synthetic signed-in owner, migrated empty DB | Seed wedding using existing test helper; create GROOM, BRIDE, JOINT via HTTP | Three independent receptions | Wedding helper uses raw domain+DB creation; full HTTP wedding setup is separately tested by WeddingSetupApiTests |
| 2 | No guests | Create same family/name/phone/email with ExpectedPeople4 in GROOM and BRIDE | Different guest IDs and token links; shared commercial usage8 | No identity linkage; each guest remains independent |
| 3 | Usage8 | Preview/import contactless guest1 and family2 into GROOM; repeat identical key/body | Exactly4 guest records, usage11 | Structured rows; spreadsheet parsing/browser preview is not tested |
| 4 | No published GROOM card | Save document and publish; anonymous GET token invitation | Published snapshot exists and public GET200 | No real message sent; publication is independent from provider delivery |
| 5 | Same family invited to both | GROOM ATTENDING4; BRIDE DECLINED | Independent response state; reserved usage11 unchanged | This directly exercises split reception decisions via separate tokens, not a consolidated RSVP form |
| 6 | Confirmed GROOM family4 | Create table capacity4; assign four places | Four seat assignments | Real manual assignment API; frontend drag rendering absent |
| 7 | No arrivals | Check in first2 places | Actual arrivals2 | Partial party arrival supported |
| 8 | Two not-yet-arrived places | Two concurrent counters submit remaining2 | Exactly4 actual arrivals | Unique place insert and wedding/guest lock prevent duplicates |
| 9 | GROOM places/guest known | Submit same guest/places to BRIDE counter | HTTP404; no cross-reception arrival | Object scope enforced |
| 10 | Actual4, seated4, reserved11 | Guest changes GROOM answer to DECLINED | Actual4 retained; seats4 retained; reserved11 retained; two immutable RSVP history rows | Planning/RSVP/actual counts remain separate |
| 11 | Active receptions | Completion | BLOCKED: no completion API/state | No fabricated completed-event report or lock |

## Executed destructive import failure injection

`ImportShrinkMustNotEraseCounterVerifiedActualAttendance`: OPTIONAL policy; four unnamed places; position4 checked in. Import shrink to2 returns201, removes that place and cascades arrival deletion. Before actual1, after actual0. Test FAIL (F01). This is the operational exception that the happy-path lifecycle did not protect.

## Concurrent shared table quota injection

`ConcurrentReceptionTablesMustRespectSharedTableQuota`: real plan limit1; GROOM/BRIDE empty seating. Fixture holds wedding row lock, starts both real HTTP requests, observes two blocked DB writers, releases lock and checks final persisted table count. Both responses200, persisted count2 despite limit1; test FAIL (F02). No mocked quota repository is used.

## Complementary existing integrated fixtures

These are separate test fixtures, not invented steps of the single simulation above. Their actual outcomes are recorded in 04/05:

- New focused audit test `RsvpGrowthAtFullCommercialQuotaDoesNotIncreaseReservedUsage` PASS: commercial limit2 and usage2; guest RSVP ATTENDING6 is saved and flagged, ExpectedPeople stays2, place count grows to6, and an explicit extra-companion arrival is rejected403 without adding an actual arrival. This verifies SC04's distinction between reserved quota and RSVP headcount at the exact commercial boundary.

- `RsvpApiTests.WeddingWithThirtyImportedInvitationsFlowsThroughRsvpAndSeating`: 30 imported invitations, family/individual/undecided, seating before RSVP, over-threshold acceptance, host lock/request approval, side-filtered dashboards and counts.
- `ReceptionGuestRsvpApiTests.ConcurrentReceptionsShareQuotaIncludingUnmigratedLegacyAndArchiveRestore`: retained legacy usage46; competing reception+3 creates; only one wins; archive/fill/restore; import party increase/decrease; positive delta rejection.
- `ReceptionCounterScopeTests.CounterUsesSharedQuotaAndReceptionPolicyWithoutTokenOrDirectIdBypass`: quota5; new walk-ins compete for last place; extra companion rejected at quota; wrong reception QR/direct-ID rejected; counter verified arrival and policy lock.
- `ReceptionWalkInApiTests`: capacity, idempotency replay, void, disabled walks and archived invitation handling.
- `InvitationMessagingApiTests` / `ReceptionInvitationApiTests`: fake sender, publication/copy isolation, enqueue/dedupe/provider-state behavior. No actual email/SMS delivered.
- `RsvpReminderApiTests`: manual/automatic reminder rules, MAYBE text, firm-response cancellation, disabled/deadline/permission rules using fake sender. Does not prove no obsolete send after dispatch admission.
- `ReceptionDeletionTests.PopulatedDeletionReleases450To300AndPreservesSharedFinancialCommunicationAndLegacyData`: populated GROOM/BRIDE/JOINT, target RSVP/check-in/published invitation, deletion from450 reserved places to300, retained communication/financial/legacy evidence.
- Other `ReceptionDeletionTests`: concurrent writer fencing, in-flight outcome reconciliation, rollback injection, post-commit cleanup retry, history anomaly safety and whole-wedding cleanup.

## Remaining simulation limits

The single fixture does not execute actual delivery, reminders, every guest group/VIP, every import conflict, reception deletion, or every requested numeric companion boundary in one continuous history. Existing fixtures cover many of those independently; 04 retains uncovered branches. Completion/reopen, unified RSVP, frontend screens and offline check-in cannot be executed from this repository. No test result substitutes for those missing boundaries.
