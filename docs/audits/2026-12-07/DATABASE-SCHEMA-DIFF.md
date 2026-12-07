# Database Schema Diff Report

## 1. Summary

- **Old Documented Tables (Report 7 Baseline)**: 72
- **Current Physical & Documented Application Tables**: 74
- **Added Tables**: 3
- **Removed Tables**: 1
- **Renamed Tables**: 20
- **Primary Key Changes**: 2
- **Foreign Key Changes**: 17 tables
- **Unchanged Tables (name, PK, and FKs identical)**: 46

## 2. Added Tables

- **`parties`** (PK: `Id`) — Wedding-wide guest party profiles, leader reference, and hub token.
  - `(WeddingId) → weddings (id)`
  - `(WeddingId, Id, LeaderGuestId) → guests (WeddingId, PartyId, Id)`
- **`guests`** (PK: `Id`) — Individual guest identities shared across receptions.
  - `(WeddingId, PartyId) → parties (WeddingId, Id)`
  - `(WeddingId) → weddings (id)`
- **`reception_arrival_records`** (PK: `Id`) — Reception desk intake records for unannounced or pending-verification arrivals.
  - `(LinkedGuestId) → reception_invitations (Id)`
  - `(WeddingId, ReceptionId) → wedding_receptions (WeddingId, Id)`
  - `(WeddingId) → weddings (id)`

## 3. Removed Tables

- **`planning_participants`** — Removed; individual attendee identity moved to `guests`, and per-reception slot allocation/RSVP moved to `invitation_slots`.

## 4. Renamed Tables

- **`planning_guests` → `reception_invitations`**
- **`planning_places` → `invitation_slots`**
- **`planning_request_receipts` → `idempotency_receipts`**
- **`planning_import_tasks` → `guest_import_tasks`**
- **`planning_rsvps` → `rsvp_responses`**
- **`planning_rsvp_history` → `rsvp_response_history`**
- **`planning_dietary_notes` → `slot_dietary_notes`**
- **`planning_rsvp_requests` → `rsvp_change_requests`**
- **`planning_rsvp_locks` → `invitation_rsvp_locks`**
- **`planning_rsvp_settings` → `wedding_rsvp_settings`**
- **`planning_rsvp_reminders` → `rsvp_reminders`**
- **`planning_seating_plans` → `seating_plans`**
- **`planning_tables` → `seating_tables`**
- **`planning_seat_assignments` → `seat_assignments`**
- **`planning_check_ins` → `guest_check_ins`**
- **`planning_gift_accounts` → `gift_bank_accounts`**
- **`planning_gift_bank_hubs` → `gift_bank_hubs`**
- **`planning_gifts` → `gifts`**
- **`planning_gift_proofs` → `gift_proofs`**
- **`planning_gift_transactions` → `gift_transactions`**

## 5. Primary Key Changes

- **`role_claims`**: `Id` → `id` *(matches PostgreSQL column casing)*
- **`user_claims`**: `Id` → `id` *(matches PostgreSQL column casing)*

## 6. Foreign Key Changes

### `gift_proofs (formerly planning_gift_proofs)`
- **Changed**: `(guest_id) → planning_guests (Id)` → `(guest_id) → reception_invitations (Id)`

### `gift_transactions (formerly planning_gift_transactions)`
- **Changed**: `(gift_id) → planning_gifts (id)` → `(gift_id) → gifts (id)`

### `gifts (formerly planning_gifts)`
- **Changed**: `(account_id) → planning_gift_accounts (id)` → `(account_id) → gift_bank_accounts (id)`
- **Changed**: `(guest_id) → planning_guests (Id)` → `(guest_id) → reception_invitations (Id)`
- **Changed**: `(participant_id) → planning_participants (Id)` → `(participant_id) → invitation_slots (Id)`
- **Changed**: `(proof_id) → planning_gift_proofs (id)` → `(proof_id) → gift_proofs (id)`

### `guest_check_ins (formerly planning_check_ins)`
- **Changed**: `(GuestId) → planning_guests (Id)` → `(GuestId) → reception_invitations (Id)`
- **Changed**: `(ParticipantId) → planning_participants (Id)` → `(ParticipantId) → invitation_slots (Id)`
- **Changed**: `(PlaceId) → planning_places (Id)` → `(PlaceId) → invitation_slots (Id)`

### `guest_import_tasks (formerly planning_import_tasks)`
- **Changed**: `(GuestId) → planning_guests (Id)` → `(GuestId) → reception_invitations (Id)`
- **Changed**: `(ImportId) → planning_request_receipts (Id)` → `(ImportId) → idempotency_receipts (Id)`
- **Added**: `(WeddingGuestId) → parties (Id)`

### `invitation_rsvp_locks (formerly planning_rsvp_locks)`
- **Changed**: `(guest_id) → planning_guests (Id)` → `(guest_id) → reception_invitations (Id)`

### `invitation_send_jobs`
- **Removed**: `(planning_guest_id) → planning_guests (Id)`
- **Added**: `(party_id) → parties (Id)`
- **Added**: `(reception_invitation_id) → reception_invitations (Id)`

### `invitation_slots (formerly planning_places)`
- **Removed**: `(GuestId) → planning_guests (Id)`
- **Removed**: `(ParticipantId) → planning_participants (Id)`
- **Added**: `(WeddingId, PartyId, InvitationId) → reception_invitations (WeddingId, WeddingGuestId, Id)`
- **Added**: `(WeddingId, PartyId, PersonGuestId) → guests (WeddingId, PartyId, Id)`

### `reception_invitations (formerly planning_guests)`
- **Added**: `(WeddingId, WeddingGuestId) → parties (WeddingId, Id)`

### `rsvp_change_requests (formerly planning_rsvp_requests)`
- **Changed**: `(guest_id) → planning_guests (Id)` → `(guest_id) → reception_invitations (Id)`

### `rsvp_reminders (formerly planning_rsvp_reminders)`
- **Changed**: `(guest_id) → planning_guests (Id)` → `(guest_id) → reception_invitations (Id)`

### `rsvp_response_history (formerly planning_rsvp_history)`
- **Changed**: `(actor_guest_id) → planning_guests (Id)` → `(actor_guest_id) → reception_invitations (Id)`
- **Changed**: `(rsvp_id) → planning_rsvps (id)` → `(rsvp_id) → rsvp_responses (id)`

### `rsvp_responses (formerly planning_rsvps)`
- **Changed**: `(guest_id) → planning_guests (Id)` → `(guest_id) → reception_invitations (Id)`

### `seat_assignments (formerly planning_seat_assignments)`
- **Changed**: `(PlaceId) → planning_places (Id)` → `(PlaceId) → invitation_slots (Id)`
- **Changed**: `(TableId) → planning_tables (Id)` → `(TableId) → seating_tables (Id)`

### `slot_dietary_notes (formerly planning_dietary_notes)`
- **Changed**: `(participant_id) → planning_participants (Id)` → `(participant_id) → invitation_slots (Id)`

### `thank_you_messages`
- **Changed**: `(guest_id) → planning_guests (Id)` → `(guest_id) → reception_invitations (Id)`

### `thank_you_send_jobs`
- **Changed**: `(guest_id) → planning_guests (Id)` → `(guest_id) → reception_invitations (Id)`

## 7. Business Description Changes

- **`reception_invitations`** *(formerly `planning_guests`)*: Per-reception invitation allocations linked to a wedding-wide `parties` record.
- **`invitation_slots`** *(formerly `planning_places`)*: Reception attendance/seating slots optionally linked to a `guests` identity.
- **`slot_dietary_notes`** *(formerly `planning_dietary_notes`)*: Dietary notes scoped to individual `invitation_slots`.
- **`wedding_rsvp_settings`** *(formerly `planning_rsvp_settings`)*: Wedding-level + optional reception-scoped RSVP settings.
- **`gift_bank_accounts`** *(formerly `planning_gift_accounts`)*: Couple receiving bank accounts for VietQR / BankHub transfers.

## 8. Verification Summary

- **Result**: **PASS (VERIFIED)**
- **Coverage**: 74/74 physical application tables documented (`0` missing, `0` unexpected, `0` duplicates, `0` PK/FK mismatches, `0` schema drift).
- **Technical Evidence**: Recorded in `DATABASE-SCHEMA-VERIFICATION.md`.
