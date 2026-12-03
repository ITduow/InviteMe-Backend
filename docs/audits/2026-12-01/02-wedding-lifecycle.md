# Actual wedding lifecycle

IMPLEMENTED backend lifecycle; UI rendering/navigation is UNKNOWN because frontend code is absent.

```mermaid
flowchart TD
 A[Authenticated owner creates Wedding] --> B[Shared setup and FREE plan]
 B --> C[Create GROOM / BRIDE / JOINT receptions]
 B --> L[Retained legacy NULL reception data]
 C --> D[Reception information and RSVP/check-in policy]
 D --> E[Create guests or protected import preview]
 E --> F[Explicit duplicate decisions and transactional import]
 F --> G[Draft invitation and publish snapshot]
 G --> H[Enqueue individual recipient delivery jobs]
 H --> I[Lease / dispatch fence / provider / receipt]
 G --> J[Guest token resolves one guest and reception]
 J --> K{RSVP deadline or guest lock?}
 K -->|Open| M[Save response, people, places and immutable history]
 K -->|Locked or late| N[Pending change request]
 N -->|Host approval| M
 M --> O[Review seating warnings; arrange and publish seating]
 H --> P[Manual or automatic reminders]
 P -->|Eligibility revalidation| I
 O --> Q[Reception staff search or QR lookup]
 Q --> R[Selected places check in once]
 Q --> S[Explicit walk-in / companions subject to policy and quotas]
 R --> T[Arrival summary and history]
 S --> T
 T --> U[Completion / finalization unsupported]
 C --> V[Deletion preview and impact acknowledgement]
 V --> W[DELETING fence; cancel / reconcile in-flight dispatches]
 W --> X[Transactional purge and retained evidence]
```

Each reception has independent guests, responses, invitation snapshot, seating, arrival records, deadlines and check-in policy. Commercial guest-place quota is shared across the wedding, including legacy NULL-reception guests. Matching contact information across receptions does not create a shared person identity. There is no discovered consolidated multi-reception token/response workflow.

Deletion request/fencing does not immediately release reserved guest quota: usage sums nonarchived guest rows regardless of reception status, so quota is released when those rows are purged. The deletion operation can remain awaiting reconciliation or review while the reservation still exists. Sending/reminder consumption may intentionally remain retained after purge, independently of guest-place release.

Invitation publication is a content snapshot. Reception operational date/deadline is separately configured; do not assume changing reception information rewrites an already published design. Seating publication is visibility, not a final lock. Passing the event end time does not move a reception into a completed state.

The four counts are independent: reserved commercial capacity = active guests' ExpectedPeople; confirmed attendees = RSVP/participant attendance; seated places = assignments including retained seats requiring review; actual arrivals = distinct checked-in places. RSVP can expand places without changing ExpectedPeople. The explicit walk-in path can increase ExpectedPeople and must check its positive quota delta.

## Independent states

```mermaid
flowchart LR
 subgraph RSVP
  P[No response] --> Y[ATTENDING]
  P --> M[MAYBE]
  P --> N[DECLINED]
  Y <--> N
  Y <--> M
  M <--> N
 end
 subgraph Seating
  S0[Unassigned] <--> S1[Assigned]
  V0[Private] <--> V1[Published visibility]
 end
 subgraph ActualAttendance
  A0[Place not checked in] --> A1[Place checked in once]
  A1 -->|Explicit audited staff void| A0
 end
 Y -. eligibility and warning updates .-> S1
 Y -. policy checked at arrival .-> A1
 N -. retains seats, flags review .-> S1
 N -. does not erase existing arrivals .-> A1
```

The dashed arrows describe interaction, not automatic state conversion. RSVP, seating visibility and actual attendance are independent dimensions. Completion does not appear because the implementation has no such transition.

## Delivery and operational information

Invitation queueing snapshots recipient, rendered message, links and (for email) HTML/plain content into jobs. Changing a guest's contact or reception date does not rewrite an already queued invitation message. The token target itself resolves the current published invitation snapshot, so a previously delivered message can contain older event copy while its link shows the latest republished design. Manual resend/retry must be evaluated against the stored job contract, not assumed to regenerate current copy.

Reminders behave differently: ClaimDueAsync reads the current guest name/email/token and current reception deadline/policy into its job projection. The stored reminder recipient is not necessarily the final current email used by the processor. Eligibility is checked again at dispatch admission, but the external send happens after admission commits; a response or configuration change in that interval cannot be assumed to retract an admitted email. These boundaries need product messaging policy and provider failure tests, not frontend-only validation.

Source anchors: `InvitationMessagingStore.QueueAsync` and `ClaimDueAsync`; `RsvpReminderStore.ContextAsync`, `ClaimDueAsync`, `CanDispatchAsync`; `RsvpReminderProcessor.DeliverAsync`. Exact line navigation is in [source-evidence-index.md](source-evidence-index.md).
