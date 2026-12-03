# Product gaps and unresolved decisions

## Completion and historical authority

NOT IMPLEMENTED: reception completion/reopen, final attendance report, permanent seating finalization, and a completed-event mutation policy. The enum is ACTIVE/DELETING (`src/InviteMe.Domain/Weddings/WeddingReception.cs:8` (`public enum WeddingReceptionStatus`)); passing EndsAt does not close a reception. Wedding ARCHIVED belongs to deletion, not completion. SC19/20/28 cannot be passed by substituting deletion for completion.

PROPOSED alternatives: (A) keep event time informational and allow edits with audit; (B) add reception COMPLETE with selective correction permissions; (C) add hard closure with explicit reopen and correction ledger. B supports one finished/one upcoming reception but needs transaction fences across RSVP/import/seating/counters/jobs. C maximizes historical stability but complicates late arrivals. Product must define whether wedding completion derives from all receptions or is independent, and when shared quota remains reserved/released.

## Extra companions, physical capacity and late arrivals

IMPLEMENTED: RSVP over-threshold/capacity is accepted and warned; explicit counter additions increase reserved ExpectedPeople when necessary and reject over commercial quota or physical attending capacity; ordinary check-in records existing places. No operational start/end/cutoff gate was found. PROPOSED policies for full-quota extra arrivals: reject; owner-approved audited override; or record actual arrivals separately while preserving commercial reservation. The last two require explicit rules for physical capacity, overflow seating and billing. Do not silently choose one. Time-based cutoff, late-arrival warnings and offline reconciliation remain undefined/unverified.

## Unified multi-reception invitations

NOT IMPLEMENTED: shared person identity, consolidated token, partial multi-reception response form and person-level messaging dedupe. Existing records are independent. Options: independent messages (simple, may repeat contact); aggregate UI over explicit linked identity (better experience, harder authorization/consent and per-reception versioning); single campaign with multiple token links (less identity coupling, still multiple independent responses). SC29 is BLOCKED, not a failed implementation of a promised existing endpoint.

## Dates, snapshots and reminders

IMPLEMENTED: reception date/deadline updates do not rewrite published design snapshots; unpublished-change detection compares document/wording/music only. Existing tests deliberately preserve that separation. PROPOSED: maintain explicit manual republish policy with warning; or render operational date live; or snapshot an operational-info version and require acknowledgement/republication. Each has different historical and delivery implications. Already consumed AUTO_3D/AUTO_1D reminder kinds are not automatically a fresh campaign when a deadline changes. Define rescheduling/re-notification policy and consent for repeats.

## Delivery uncertainty

IMPLEMENTED: leases and dispatch receipts; SMS uncertainty states; per-record dedupe. UNKNOWN: exactly-once SMTP send across provider success/process crash, provider delivery latency, distributed worker failure windows and real payment settlement. PROPOSED: provider idempotency where supported, or explicit at-least-once contract with operational reconciliation. A queued job or HTTP 200 alone proves no delivery.

## Guest identity, naming and restore

IMPLEMENTED: active normalized phone/email restrictions within reception; normalized-name walk-in collision guard; name similarity suggestions. PROPOSED: define shared household contact handling and same-name unrelated walk-ins. Do not infer a person identity from matching name/contact. Cross-reception move is not a discovered first-class workflow; recreate/archive changes tokens and history rather than preserving linked identity. No dedicated public token rotation/revoke action was found outside archive/deletion.

## UI, files and infrastructure

UNKNOWN: frontend import file parsing (backend accepts structured rows), drag/drop rendering, user error feedback, offline/mobile retries, full browser E2E, and actual external payment/messaging behavior. No frontend project is present. Source-only constraints cannot establish a deployed database's state. Tests use migrated disposable PostgreSQL 17, not production. Audit logs preserve some evidence but do not compensate for arrival rows disappearing from operational summaries (F01).
