# Executed test results

Audit date: 2026-12-01. All counts below are parsed from actual TRX files. Unit/theory rows are automated cases, not acceptance-family completion. Skipped baseline database tests are superseded only when actually executed in a later run.

| Run artifact | Passed | Failed | Skipped | Total |
|---|---:|---:|---:|---:|
| `baseline_net10.0_20261201205148.trx` | 488 | 0 | 0 | 488 |
| `baseline_net10.0_20261201205246.trx` | 70 | 1 | 172 | 243 |
| `audit-isolated_net10.0_20261201205831.trx` | 2 | 1 | 0 | 3 |
| `audit-final_net10.0_20261201210206.trx` | 1 | 2 | 0 | 3 |
| `quota-rsvp_net10.0_20261201210509.trx` | 1 | 0 | 0 | 1 |
| `postgres_net10.0_20261201211516.trx` | 172 | 0 | 0 | 172 |

Latest result per unique automated case: **735 discovered; 735 executed; 733 passed; 2 failed; 0 skipped/not executed.**

The 30 requested business scenario families remain a separate coverage ledger in 04. Four product-family blockers are SC19, SC20, SC28, SC29; UI E2E is unavailable. Passing selected assertions does not certify every branch of a family.

## Commands and isolation

```powershell
dotnet test InviteMe.sln --logger 'trx;LogFilePrefix=baseline' --results-directory 'C:/Users/Admin/.codex/artifacts/InviteMe/2026-12-01/lifecycle-audit'
$env:INVITEME_TEST_POSTGRES='1'
$env:InvitationMessaging__WorkerEnabled='false'; $env:RsvpReminders__WorkerEnabled='false'
$env:ThankYouMessages__WorkerEnabled='false'; $env:WeddingDeletion__WorkerEnabled='false'
$env:MultiReception__DeletionWorkerEnabled='false'
$env:Smtp__Host='127.0.0.1'; $env:Smtp__Port='1'
$env:Smtp__UserName='audit-fixture'; $env:Smtp__Password='audit-fixture'
$env:InvitationMessaging__Sms__Provider='Mock'
dotnet test tests/InviteMe.IntegrationTests --no-restore --filter 'Category=PostgreSQL' --logger 'trx;LogFilePrefix=postgres' --results-directory 'C:/Users/Admin/.codex/artifacts/InviteMe/2026-12-01/lifecycle-audit'
dotnet test tests/InviteMe.IntegrationTests --artifacts-path 'C:/Users/Admin/.codex/artifacts/InviteMe/2026-12-01/lifecycle-audit/build' --filter 'FullyQualifiedName~WeddingLifecycleAuditTests|FullyQualifiedName~PointerBroadcasterDeliversTheLatestTrailingSampleOnlyToOtherSeatingViewers' --logger 'trx;LogFilePrefix=audit-isolated' --results-directory 'C:/Users/Admin/.codex/artifacts/InviteMe/2026-12-01/lifecycle-audit'
dotnet test tests/InviteMe.IntegrationTests --artifacts-path 'C:/Users/Admin/.codex/artifacts/InviteMe/2026-12-01/lifecycle-audit/build' --filter 'FullyQualifiedName~WeddingLifecycleAuditTests' --logger 'trx;LogFilePrefix=audit-final' --results-directory 'C:/Users/Admin/.codex/artifacts/InviteMe/2026-12-01/lifecycle-audit'
dotnet test tests/InviteMe.IntegrationTests --artifacts-path 'C:/Users/Admin/.codex/artifacts/InviteMe/2026-12-01/lifecycle-audit/build' --filter 'FullyQualifiedName~RsvpGrowthAtFullCommercialQuota' --logger 'trx;LogFilePrefix=quota-rsvp' --results-directory 'C:/Users/Admin/.codex/artifacts/InviteMe/2026-12-01/lifecycle-audit'
```

PostgreSQL 17 runs through Testcontainers. Existing InDatabase creates a UUID database, migrates it and drops it with FORCE in finally. Docker was initially stopped and was started for the audit. No existing application database or production credentials were used. Invitation/reminder/thank-you/deletion hosted workers were disabled through test configuration/environment where not explicitly tested; dedicated worker tests use their sender fakes. SMTP environment for the broad database run pointed to loopback port 1 and SMS to Mock. No live payment transaction was requested.

An initial attempt to rebuild the integration assembly while its PostgreSQL run held the DLL hit MSB3027/MSB3021 (audit.log). This is audit orchestration failure, not a product test result. Subsequent audit builds use an external artifacts path. Production source was not modified.

## Failures and diagnostic retries

### InviteMe.IntegrationTests.PlanningRealtimeTests.PointerBroadcasterDeliversTheLatestTrailingSampleOnlyToOtherSeatingViewers

Run: `baseline_net10.0_20261201205246.trx`. Latest outcome: **Passed**.

```text
System.TimeoutException : The operation has timed out.
   at InviteMe.IntegrationTests.PlanningRealtimeTests.PointerBroadcasterDeliversTheLatestTrailingSampleOnlyToOtherSeatingViewers() in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\PlanningRealtimeTests.cs:line 31
   at InviteMe.IntegrationTests.PlanningRealtimeTests.PointerBroadcasterDeliversTheLatestTrailingSampleOnlyToOtherSeatingViewers() in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\PlanningRealtimeTests.cs:line 37
--- End of stack trace from previous location ---
```

### InviteMe.IntegrationTests.WeddingLifecycleAuditTests.ImportShrinkMustNotEraseCounterVerifiedActualAttendance

Run: `audit-isolated_net10.0_20261201205831.trx`. Latest outcome: **Failed**.

```text
Assert.Equal() Failure: Values differ
Expected: 1
Actual:   0
   at InviteMe.IntegrationTests.WeddingLifecycleAuditTests.<ImportShrinkMustNotEraseCounterVerifiedActualAttendance>b__3_0(InviteMeDbContext db) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\WeddingLifecycleAuditTests.cs:line 111
   at InviteMe.IntegrationTests.WeddingLifecycleAuditTests.<ImportShrinkMustNotEraseCounterVerifiedActualAttendance>b__3_0(InviteMeDbContext db) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\WeddingLifecycleAuditTests.cs:line 111
   at InviteMe.IntegrationTests.SchemaV2MigrationTests.InDatabase(Func`2 test) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\SchemaV2MigrationTests.cs:line 199
   at InviteMe.IntegrationTests.SchemaV2MigrationTests.InDatabase(Func`2 test) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\SchemaV2MigrationTests.cs:line 199
   at InviteMe.IntegrationTests.SchemaV2MigrationTests.InDatabase(Func`2 test) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\SchemaV2MigrationTests.cs:line 209
   at InviteMe.IntegrationTests.SchemaV2MigrationTests.InDatabase(Func`2 test) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\SchemaV2MigrationTests.cs:line 209
--- End of stack trace from previous location ---
```

```text
Shrink import HTTP 201: {"importId":"8e6d830f-1ab6-4d2b-be53-20a175f7441f","createdGuestCount":0,"createdPlaceCount":0,"items":[],"warnings":[],"skippedCount":0,"skipped":[],"updatedGuestCount":1,"noChangeCount":0,"updated":[{"rowNumber":2,"guestId":"0cebdc2d-8bc0-4a67-bbd2-903c5f4d00b4","expectedPeople":2,"action":"UPDATE"}],"noChange":[],"tasks":[]}
Actual attendance before=1; after=0; remaining places=2
```

### InviteMe.IntegrationTests.WeddingLifecycleAuditTests.ConcurrentReceptionTablesMustRespectSharedTableQuota

Run: `audit-final_net10.0_20261201210206.trx`. Latest outcome: **Failed**.

```text
Assert.Equal() Failure: Values differ
Expected: 1
Actual:   2
   at InviteMe.IntegrationTests.WeddingLifecycleAuditTests.<ConcurrentReceptionTablesMustRespectSharedTableQuota>b__4_0(InviteMeDbContext db) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\WeddingLifecycleAuditTests.cs:line 155
   at InviteMe.IntegrationTests.WeddingLifecycleAuditTests.<ConcurrentReceptionTablesMustRespectSharedTableQuota>b__4_0(InviteMeDbContext db) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\WeddingLifecycleAuditTests.cs:line 155
   at InviteMe.IntegrationTests.WeddingLifecycleAuditTests.<ConcurrentReceptionTablesMustRespectSharedTableQuota>b__4_0(InviteMeDbContext db) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\WeddingLifecycleAuditTests.cs:line 155
   at InviteMe.IntegrationTests.WeddingLifecycleAuditTests.<ConcurrentReceptionTablesMustRespectSharedTableQuota>b__4_0(InviteMeDbContext db) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\WeddingLifecycleAuditTests.cs:line 155
   at InviteMe.IntegrationTests.SchemaV2MigrationTests.InDatabase(Func`2 test) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\SchemaV2MigrationTests.cs:line 199
   at InviteMe.IntegrationTests.SchemaV2MigrationTests.InDatabase(Func`2 test) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\SchemaV2MigrationTests.cs:line 199
   at InviteMe.IntegrationTests.SchemaV2MigrationTests.InDatabase(Func`2 test) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\SchemaV2MigrationTests.cs:line 209
   at InviteMe.IntegrationTests.SchemaV2MigrationTests.InDatabase(Func`2 test) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\SchemaV2MigrationTests.cs:line 209
--- End of stack trace from previous location ---
```

```text
Limit=1; both requests reached DB wedding lock; HTTP=200,200; persisted tables=2
```

### InviteMe.IntegrationTests.WeddingLifecycleAuditTests.ImportShrinkMustNotEraseCounterVerifiedActualAttendance

Run: `audit-final_net10.0_20261201210206.trx`. Latest outcome: **Failed**.

```text
Assert.Equal() Failure: Values differ
Expected: 1
Actual:   0
   at InviteMe.IntegrationTests.WeddingLifecycleAuditTests.<ImportShrinkMustNotEraseCounterVerifiedActualAttendance>b__3_0(InviteMeDbContext db) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\WeddingLifecycleAuditTests.cs:line 112
   at InviteMe.IntegrationTests.WeddingLifecycleAuditTests.<ImportShrinkMustNotEraseCounterVerifiedActualAttendance>b__3_0(InviteMeDbContext db) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\WeddingLifecycleAuditTests.cs:line 112
   at InviteMe.IntegrationTests.SchemaV2MigrationTests.InDatabase(Func`2 test) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\SchemaV2MigrationTests.cs:line 199
   at InviteMe.IntegrationTests.SchemaV2MigrationTests.InDatabase(Func`2 test) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\SchemaV2MigrationTests.cs:line 199
   at InviteMe.IntegrationTests.SchemaV2MigrationTests.InDatabase(Func`2 test) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\SchemaV2MigrationTests.cs:line 209
   at InviteMe.IntegrationTests.SchemaV2MigrationTests.InDatabase(Func`2 test) in C:\Project\CapstoneBE\InviteMe-Backend\tests\InviteMe.IntegrationTests\SchemaV2MigrationTests.cs:line 209
--- End of stack trace from previous location ---
```

```text
Shrink import HTTP 201: {"importId":"aaf93232-1175-4bff-b5d4-2a98aafb348a","createdGuestCount":0,"createdPlaceCount":0,"items":[],"warnings":[],"skippedCount":0,"skipped":[],"updatedGuestCount":1,"noChangeCount":0,"updated":[{"rowNumber":2,"guestId":"146f311e-5a58-42a5-9154-3b7931929648","expectedPeople":2,"action":"UPDATE"}],"noChange":[],"tasks":[]}
Actual attendance before=1; after=0; remaining places=2
```

## Coverage limits

Database concurrency tests exercise real locks/constraints and synthetic fixtures, but cannot establish every distributed interleaving. Browser flows, provider networks, live deployment configuration, offline recovery, completed-event behavior and consolidated RSVP are not certified. Exact quota=100 is not equivalent to the fixture quota=50/5; boundaries exercised by existing tests are documented without claiming every requested numeric variant was separately executed.

Raw logs/TRX/CSV/JSON: `C:/Users/Admin/.codex/artifacts/InviteMe/2026-12-01/lifecycle-audit`. The raw files are outside the repository as instructed.
