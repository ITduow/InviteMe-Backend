# RSVP UML Class Diagram Diff Report

## 1. Classes Removed
- **`PlanningParticipant`** — Removed from codebase (`20261206100653_FourTableGuestPartySlots`); individual guest identity moved to `Guest` and slot state moved to `InvitationSlot`.

## 2. Classes Renamed / Replaced
| Old Diagram | Current Codebase | Evidence |
|---|---|---|
| `PlanningGuest` | `ReceptionInvitation` (+ `Party`, `Guest`) | `ReceptionInvitation.cs`, `Party.cs`, `Guest.cs` |
| `PlanningPlace` | `InvitationSlot` | `InvitationSlot.cs` |
| `PlanningRsvp` | `RsvpResponse` | `RsvpResponse.cs:12` |
| `PlanningRsvpHistory` | `RsvpResponseHistory` | `RsvpResponse.cs:64` |
| `PlanningRsvpRequest` | `RsvpChangeRequest` | `RsvpResponse.cs:103` |
| `PlanningRsvpLock` | `InvitationRsvpLock` | `RsvpResponse.cs:130` |
| `PlanningRsvpSettings` | `WeddingRsvpSettings` | `RsvpResponse.cs:144` |
| `PlanningDietaryNote` | `SlotDietaryNote` | `RsvpResponse.cs:91` |

## 3. Classes Added
- **`Party`** (`InviteMe.Domain.Guests`) — Wedding-wide guest party profile and `InvitationToken` for Guest Hub.
- **`Guest`** (`InviteMe.Domain.Guests`) — Individual guest identity shared across receptions.
- **`WeddingReception`** (`InviteMe.Domain.Weddings`) — Operational reception scope owning RSVP open/deadline/lock windows (`RsvpOpensAt`, `RsvpDeadline`, `RsvpLocked`, `RsvpPhase`, `ConfigureRsvp`).
- **`RsvpHubDto`** (`InviteMe.Application.Features.Rsvps`) — Multi-reception RSVP Hub response DTO returned by `PublicHubGetAsync`.

## 4. Design-Level Member Refinement (Report 4 Readability)
- **`RsvpEndpoints`**: Retains `AddRsvpApi` and `MapRsvp` (omits technical constant `GuestRateLimitPolicy` and private helpers `MapHostRoutes`, `Written`).
- **`SubmitRsvpValidator` / `SubmitRsvp`**: Retains business-critical submission fields (`ExpectedVersion`, `Decision`, `PartySize`, `Note`, `DietaryNote`, `Attendees`); omits validator length constants.
- **`RsvpHandler`**: Trimmed to 3 core dependencies (`store`, `permissions`, `changes`) and 6 representative operations (`PublicGetAsync`, `PublicCreateAsync`, `PublicHubGetAsync`, `SubmitAsync`, `ResolveRequestAsync`, `LockAsync`).
- **`RsvpDashboardHandler` / `RsvpDashboardMath`**: Retains core dependencies (`store`, `permissions`) and representative operations (`SummaryAsync`, `GuestsAsync`, `ExportAsync`, `Filter`, `Summarize`, `Csv`).
- **`RsvpDto` / `RsvpHubDto`**: Trimmed to business-critical response properties (`GuestId`, `RecipientName`, `Status`, `PartySize`, `MaxPeople`, `Locked`, `Phase`, `PendingRequest`, `Participants`; and `WeddingGuestId`, `WeddingTitle`, `RecipientName`, `Receptions`, `KnownCompanions`).
- **`IRsvpStore` / `RsvpStore`**: Trimmed to 6 representative port operations and 4 representative internal store helpers while retaining all 4 actual `RsvpStore` constructor dependencies.
- **`InviteMeDbContext`**: Added `CurrentReceptionId: Guid?`.
- **`WeddingRsvpSettings` / `RsvpResponse` / `WeddingReception`**: Retains essential identifiers, state, and core domain behaviors.

## 5. Updated Relationships & Multiplicities
- `WeddingReception` `1` — `0..*` `ReceptionInvitation` (reception scope for invitations and RSVP state).
- `Party` `1` — `0..*` `Guest` and `Party` `1` — `0..*` `ReceptionInvitation`.
- `ReceptionInvitation` `1` *◆*—— `0..*` `InvitationSlot` (composition via `Slots` collection).
- `Guest` `0..1` — `0..*` `InvitationSlot` (`occupies`; nullable `GuestId` supports unnamed slots).
- `InvitationSlot` `1` — `0..1` `SlotDietaryNote` (moved from removed `PlanningParticipant` to `InvitationSlot`).
- `ReceptionInvitation` `1` — `0..1` `RsvpResponse` (`uq_planning_rsvps_guest`).
- `RsvpResponse` `1` *◆*—— `0..*` `RsvpResponseHistory` (append-only history).
- `ReceptionInvitation` `1` — `0..*` `RsvpChangeRequest` (at most 1 `PENDING`, `0..*` total).
- `ReceptionInvitation` `1` — `0..1` `InvitationRsvpLock` (PK `guest_id`).
- All Draw.io edges bind `source` and `target` mxCell IDs and preserve the plain monochrome UML style (no added colors).
