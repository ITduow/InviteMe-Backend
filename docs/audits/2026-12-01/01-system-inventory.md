# InviteMe system inventory

Audit date: 2026-12-01. IMPLEMENTED means source-confirmed; VERIFIED requires an executed relevant test. EXPECTED refers to the supplied audit requirements or explicit source contracts; PROPOSED requires product approval; UNKNOWN means insufficient evidence. This is a backend repository: no frontend source was found. UI behavior is UNKNOWN.

| Module | User action | API/service | Data affected | Preconditions | Side effects | Implemented? |
|---|---|---|---|---|---|---|
| Wedding setup | Create/update wedding and shared settings | WeddingSetupEndpoints / WeddingSetupStore | weddings, wedding_settings, subscription | Authenticated creator; scoped permissions/version for changes | FREE subscription, audit | IMPLEMENTED |
| Membership | Invite/revoke co-host; grant permissions/groups | CoHostEndpoints / CoHostInvitationStore | members, permissions, invitations | Wedding permission; group scope | Confirmation email, audit | IMPLEMENTED |
| Receptions | Create GROOM/BRIDE/JOINT; configure dates, venue, deadline/capacity | ReceptionManagementEndpoints / ReceptionManagementStore | wedding_receptions | MultiReception enabled; ownership, expected version | Version increment; independent event information | IMPLEMENTED |
| Guests | Create, update, archive, restore | GuestPlanningEndpoints / GuestPlanningStore | planning_guests, places, participants, receipts | Permission/group scope; reception active; wedding editable | Quota checks, audit; archive revokes token/removes seating/cancels queued jobs | IMPLEMENTED |
| Import | Preview/match; create separate/update/skip rows | guest-planning/imports/check, /imports | guests, places, import tasks, receipts | Protected preview bound to scope/payload/snapshot; explicit decisions | Atomic net quota delta; follow-up tasks | IMPLEMENTED; raw spreadsheet upload/UI UNKNOWN |
| Invitation | Draft/save/copy/publish; open token link | InvitationDesignEndpoints / InvitationDesignStore | reception invitation draft/published snapshot; legacy settings | Design permission/version; public active guest/reception/owner | Audit; published snapshot independent of draft | IMPLEMENTED |
| Delivery | Preview/select recipients, enqueue and retry | InvitationMessagingEndpoints / InvitationMessagingStore / InvitationDeliveryWorker | send jobs, dispatches, retained consumption | Published invitation, channel/quota/recipient checks | External channel delivery, provider receipts, retry/uncertainty state | IMPLEMENTED |
| RSVP | View; ATTENDING/MAYBE/DECLINED; host override/accept; lock and resolve requests | RsvpEndpoints / RsvpHandler / RsvpStore | RSVP, people/places, immutable history, dietary notes, requests, locks | Token or scoped host permission; versions; late public response queues request | Seating review flags, notifications; ExpectedPeople unchanged | IMPLEMENTED |
| Reminders | Manual send; auto deadline rounds; claim/send/cancel | RsvpReminderEndpoints / RsvpReminderProcessor / RsvpReminderStore | reminder jobs, dispatch evidence | Eligible contact/invitation/response/deadline; lease | Email, retry, firm-response cancellation | IMPLEMENTED |
| Seating | Layout/table CRUD, assign/move/remove, generate/arrange, publish/unpublish | guest-planning/seating-plan / PlanningSeatingStore / GuestAccessStore | plan, tables, assignments, publication | Permissions, plan version, capacity, preview fingerprint | Post-commit realtime invalidation; drag leases | IMPLEMENTED; permanent finalization absent |
| Check-in | Search/QR lookup, place-level arrivals, void | GuestAccessEndpoints / ReceptionHandler / ReceptionStore | planning_check_ins, audit | Reception scope, permission, RSVP policy, selected place ownership | Unique place attendance; check-in policy locks | IMPLEMENTED |
| Walk-in | Add uninvited party or companions | guest-planning/walk-ins / ReceptionStore | guests, people, places, check-ins, receipt | Allowed policy; quota/physical capacity; idempotency | ExpectedPeople may grow explicitly; immediate actual attendance | IMPLEMENTED |
| Gifts | Receiving accounts/QR, manual gifts/proof and simulation | GiftEndpoints / gift persistence adapters | gift settings/records/proofs | Token/host permissions and validation by operation | Transfer reference/proof storage; no live transaction tested | IMPLEMENTED; live settlement UNKNOWN |
| Reporting | RSVP dashboard/export, arrival summary, audit | RsvpDashboardHandler / ReceptionStore / AuditEndpoints | Read models and history | Scope/group/permission | Export | IMPLEMENTED; completion report absent |
| Reception deletion | Preview/acknowledge/queue/retry/reconcile/purge | ReceptionDeletionHandler / ReceptionDeletionStore / worker | Reception-owned records; retained evidence | Separate gates, idempotency, impact version, dispatch fence | Cancels jobs, purges graph, retains financial/communication evidence, closes rooms | IMPLEMENTED |
| Wedding deletion | Archive and purge | WeddingDeletionStore / worker | Whole wedding graph | Owner/delete requirements | Cleanup and purge | IMPLEMENTED |
| Completion | Complete/reopen reception or wedding, lock all workflows | No operational completion API found | None | Product decision | None | NOT IMPLEMENTED |

## Execution paths

Host HTTP → authentication → handler permission/group checks → ReceptionScopeFilter (scoped routes) → ReceptionExecutionContext → EF shadow ReceptionId filters → store transaction → wedding row lock → expected version/business checks → mutations/audit/receipts → commit → handler invalidation. Public token flows independently resolve guest ownership and bind reception context; do not infer scope from an untrusted reception identifier.

Workers claim leased jobs and record dispatch evidence before sending. External delivery cannot be made atomic with the PostgreSQL transaction; provider outcome and reconciliation must be inspected independently of HTTP success.

## Source index

Canonical evidence lives in `src/InviteMe.Api/Endpoints/*Endpoints.cs`, `src/InviteMe.Application/Features/`, `src/InviteMe.Infrastructure/Persistence/Adapters/`, `src/InviteMe.Infrastructure/Persistence/Configurations/ReceptionExpansion.cs`, and domain entities. A generated endpoint/source index accompanies this audit after inspection. README contains stale implementation claims and is not the authority for current behavior.

## Architecture and actor boundaries

The solution contains Domain (entities/rules), Application (validation/use cases/ports), Infrastructure (EF Core/Npgsql, migrations, Identity, storage/provider adapters and workers), and API (minimal endpoints, auth composition and SignalR). Existing xUnit unit tests and PostgreSQL-gated integration tests are separate projects. No frontend package/page/component source was found in this repository; frontend action→HTTP and response→UI cannot be reconstructed beyond API contracts.

| Actor | Confirmed operational boundary | Evidence |
|---|---|---|
| Owner | Wedding scope bypass for its own permissions; only owner can manage reception information and co-host membership | `WeddingAccess.IsOwner/Allows`; `ReceptionManagementStore.LockWedding`; co-host handlers |
| Active co-host | WEDDING_VIEW comes with membership; guest/RSVP/seating work still needs delegated permission and matching group scope | `src/InviteMe.Domain/Weddings/WeddingAccess.cs:40`; permission service and scoped handlers |
| Reception staff | An authenticated wedding member with wedding-wide CHECKIN_MANAGE; creating uninvited guests needs WALK_IN_MANAGE, while adding companions needs CHECKIN_MANAGE; paid Checkin feature gate applies | `ReceptionHandler.CheckInAsync/WalkInAsync`; `WeddingAccess.Allows` |
| Guest | Anonymous rate-limited bearer token endpoints; token resolves one planning guest and its owning reception; no owner authority | `RsvpEndpoints`, `GuestAccessEndpoints`, `InvitationDesignEndpoints`; stores' token resolution |
| Background worker | Scoped service resolution, lease/job eligibility checks and reception dispatch fencing; no assumption of a logged-in host | `RsvpReminderWorker`, `InvitationDeliveryWorker`, deletion workers |
| External provider | Sender receipt or configured webhook updates delivery/payment-related state; accepted/sent/delivered are distinct outcomes | `TextbeeWebhookEndpoints`, `TextbeeDeliveryStore`, messaging worker; gift/plan adapters |
| Platform admin | No implicit wedding-data permission bypass through WeddingAccess | Permission service/access reader and authorization tests |

Some data remains wedding-wide by design: account/membership, commercial subscription/usage, shared setup/Story events, gift receiving configuration and retained financial/dispatch evidence. Reception deletion must preserve those shared roots. Legacy NULL-reception rows remain a parallel compatibility scope rather than being silently assigned to a new reception.

## Feature availability and deletion gates

MultiReception defaults enabled in reception management/scope configuration, but permanent deletion has separate enablement and compatibility gates. The old DELETE reception endpoint rejects the unsupported simple deletion contract; the implemented deletion workflow uses preview plus POST deletions, operation polling, retry and reconcile. A disabled gate is a supported deployment limitation, not proof the deletion worker code is absent. Plan entitlement gates additionally control check-in, public seating visibility and quotas. Tests that seed a legacy wedding without a subscription use unlimited entitlements and do not prove FREE-plan access.
