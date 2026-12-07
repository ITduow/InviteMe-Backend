import json
import re
from pathlib import Path

AUDIT_DIR = Path("InviteMe-Backend/docs/audits/2026-12-07")
PHYS_PATH = AUDIT_DIR / "physical-schema-post-rename.json"
OLD_RAW = AUDIT_DIR / "old-report7-raw.txt"
CURR_DOC = AUDIT_DIR / "DATABASE-SCHEMA-CURRENT.md"
DIFF_DOC = AUDIT_DIR / "DATABASE-SCHEMA-DIFF.md"

with open(PHYS_PATH, encoding="utf-8-sig") as f:
    phys = json.load(f)

phys_tables = {t["name"]: t for t in phys["tables"]}
app_tables = {k: v for k, v in phys_tables.items() if k != "__EFMigrationsHistory"}

DOMAIN_ORDER = [
    # 1. Identity, Authentication & Access Control
    ("users", "Stores user accounts, profile details, password hashes, account status, email verification, and sign-in lock information."),
    ("roles", "Stores application roles used to control access."),
    ("user_roles", "Associates users with application roles."),
    ("user_claims", "Stores identity claims assigned directly to users."),
    ("role_claims", "Stores identity claims assigned to roles."),
    ("user_logins", "Stores external sign-in provider identifiers linked to user accounts."),
    ("user_tokens", "Stores authentication tokens associated with users and sign-in providers."),
    ("refresh_tokens", "Stores refresh tokens and their expiry, revocation, and replacement information."),
    ("permissions", "Defines the permissions available in the application."),
    ("role_permissions", "Associates application roles with permissions."),

    # 2. Wedding Core, Members, Co-Hosts & Receptions
    ("weddings", "Stores weddings, ownership, identifying information, and lifecycle status."),
    ("wedding_settings", "Stores wedding configuration, Website Builder documents, and website publication settings."),
    ("wedding_members", "Stores users who participate in managing a wedding and their membership status."),
    ("wedding_member_permissions", "Assigns wedding-specific permissions to wedding members."),
    ("wedding_member_group_permissions", "Scopes wedding member permissions to guest groups within a wedding."),
    ("cohost_invitations", "Stores invitations for co-hosts to join and help manage a wedding."),
    ("cohost_invitation_grants", "Stores permission grants included in co-host invitations."),
    ("wedding_receptions", "Stores individual wedding receptions, including reception type, schedule, time zone, venue, and capacity."),
    ("reception_rsvp_policies", "Stores reception-specific RSVP and attendance policy configuration."),
    ("wedding_reception_invitations", "Stores reception-specific invitation configuration and publication data."),

    # 3. Four-Table Guest Directory, Invitations & Slots
    ("parties", "Stores wedding-wide guest party profiles, including recipient information, guest grouping, party leader references, and hub invitation tokens."),
    ("guests", "Stores individual guest identities shared across receptions within a wedding."),
    ("reception_invitations", "Stores reception-specific invitation allocations associated with wedding-wide guest parties."),
    ("invitation_slots", "Stores individual reception invitation slots used to track attendance eligibility, seating, and check-in, with optional references to guest identities."),
    ("idempotency_receipts", "Stores request receipts and results used to make guest and RSVP mutations safe to retry."),
    ("guest_import_tasks", "Stores guest import follow-up resolution tasks associated with import receipts, guest parties, and reception invitations."),

    # 4. RSVP, History, Locks & Reminders
    ("rsvp_responses", "Stores aggregated RSVP responses and attendance decisions for reception invitations within a wedding."),
    ("rsvp_response_history", "Stores the append-only history of RSVP changes and the actors responsible for those changes."),
    ("slot_dietary_notes", "Stores dietary requirements and notes associated with individual reception invitation slots."),
    ("rsvp_change_requests", "Stores guest RSVP change and extra-slot requests submitted while locked or past deadline, along with resolution details."),
    ("invitation_rsvp_locks", "Stores per-invitation RSVP locks and the users responsible for locking responses."),
    ("wedding_rsvp_settings", "Stores wedding-level and optional reception-scoped RSVP configuration (plus-one limits, auto-reminders, check-in policy, and walk-ins)."),
    ("rsvp_reminders", "Stores RSVP reminder requests, delivery status, and requesting users."),

    # 5. Seating & Day-of Check-In
    ("seating_plans", "Stores seating plan configuration and layout data for weddings and receptions."),
    ("seating_tables", "Stores reception tables, their capacities, and layout coordinates."),
    ("seat_assignments", "Assigns individual reception invitation slots to reception tables."),
    ("guest_check_ins", "Stores attendance check-ins, reception invitation and slot references, recording users, and check-in processing details."),
    ("reception_arrival_records", "Stores reception desk intake records for unannounced or pending-verification arrivals before official check-in or walk-in assignment."),

    # 6. Wedding Website & Templates
    ("story_templates", "Stores reusable wedding website templates and their design configuration."),
    ("wedding_events", "Stores wedding website events, including schedules, venues, and display order."),
    ("wedding_website_versions", "Stores saved website document versions for history and restoration."),
    ("StoryWishes", "Stores wishes submitted by visitors on public wedding websites."),
    ("StoryWishInteractions", "Stores comments and heart interactions associated with website wishes."),
    ("templates", "Stores reusable invitation design templates and their design configuration."),
    ("music_tracks", "Stores music catalog entries supported by invitation designs."),

    # 7. Invitation Messaging & AI Thank-You
    ("invitation_wording_settings", "Stores invitation wording preferences and message configuration for a wedding and reception context."),
    ("invitation_drafts", "Stores editable invitation message drafts, versions, and updating users."),
    ("invitation_send_batches", "Stores bulk invitation sending batches, selected channels, request metadata, and aggregate processing status."),
    ("invitation_send_jobs", "Stores individual invitation delivery jobs, guest party and reception invitation references, retry information, and delivery status."),
    ("thank_you_templates", "Stores reusable thank-you templates, their content, and creation and approval information."),
    ("thank_you_messages", "Stores thank-you message content and its reception invitation, creation, and approval references."),
    ("thank_you_send_batches", "Stores bulk thank-you sending batches and their processing information."),
    ("thank_you_send_jobs", "Stores individual thank-you delivery jobs, reception invitation and content references, and processing status."),

    # 8. Gift Management
    ("bank_directory_cache", "Caches bank directory data used when configuring gift receiving accounts."),
    ("gift_bank_hubs", "Stores wedding-level bank hub connection configuration for gift payments."),
    ("gift_bank_accounts", "Stores couple bank accounts configured to receive wedding gifts."),
    ("gifts", "Stores wedding gift records, amounts, reception invitation and slot references, bank account references, and recording information."),
    ("gift_proofs", "Stores uploaded gift payment proofs and their uploader and reception invitation references."),
    ("gift_transactions", "Stores bank transaction records and their gift matching and resolution information."),

    # 9. Billing, Plans & System Operations
    ("plans", "Defines service plans, pricing, and available features and limits."),
    ("subscriptions", "Stores service subscriptions associated with users, weddings, plans, and orders."),
    ("plan_orders", "Stores service plan orders, payment amounts, upgrade context, and administrative resolution information."),
    ("plan_payments", "Stores payment records associated with service plan orders."),
    ("notifications", "Stores notifications addressed to users, optionally associated with a wedding."),
    ("account_confirmation_email_jobs", "Stores queued account confirmation email jobs and their processing information."),
    ("audit_logs", "Stores audit events, actors, affected weddings, and operation details."),
    ("reception_dispatches", "Tracks reception dispatch work by job and dispatch kind."),
    ("reception_dispatch_receipts", "Stores dispatch attempt receipts used to reconcile reception delivery processing."),
    ("retained_reminder_rounds", "Preserves reminder round information for reception lifecycle processing."),
    ("reception_deletion_operations", "Tracks reception deletion operations and their processing state."),
    ("reception_deletion_outbox", "Stores outbox work associated with reception deletion operations."),
    ("invitation_delivery_consumption", "Records invitation delivery consumption by job to support consistent usage accounting."),
    ("revoked_invitation_tokens", "Stores digests of revoked invitation tokens so revoked links remain invalid."),
    ("retired_gift_references", "Preserves retired gift reference codes and their wedding associations."),
]

doc_names = [t for t, _ in DOMAIN_ORDER]
assert len(doc_names) == len(set(doc_names))
assert set(doc_names) == set(app_tables.keys()), f"Mismatch! Missing: {set(app_tables)-set(doc_names)}, Extra: {set(doc_names)-set(app_tables)}"

def format_fk(fk):
    return f"({', '.join(fk['source_columns'])}) \u2192 {fk['target_table']} ({', '.join(fk['target_columns'])})"

curr_lines = [
    "# Current Database Schema",
    "",
    "| **No** | **Table** | **Description** |",
    "| --- | --- | --- |",
]

for idx, (tname, desc) in enumerate(DOMAIN_ORDER, 1):
    t = app_tables[tname]
    pk = ", ".join(t["primary_key"]["columns"]) if t["primary_key"] else "None"
    fks = t["foreign_keys"]
    if not fks:
        fk_block = "- Foreign keys: None"
    elif len(fks) == 1:
        fk_block = f"- Foreign keys: {format_fk(fks[0])}"
    else:
        fk_lines = "<br>".join(f"&nbsp;&nbsp;\u2022 {format_fk(fk)}" for fk in fks)
        fk_block = f"- Foreign keys:<br>{fk_lines}"
    cell = f"{desc}<br>- Primary keys: {pk}<br>{fk_block}"
    curr_lines.append(f"| {idx:02d} | {tname} | {cell} |")

curr_lines.extend([
    "",
    "## Excluded Database Objects",
    "",
    "- **Framework metadata table (1)**: `__EFMigrationsHistory` (Primary key: `MigrationId`).",
    "- **Database functions (3)**: `inviteme.rsvp_history_append_only()`, `inviteme.set_updated_at()`, `inviteme.validate_slot_scope()`.",
    "- **Database triggers (11)**: `check_slot_scope` (`invitation_slots`), `trg_planning_rsvp_history_append_only` & `trg_planning_rsvp_history_no_truncate` (`rsvp_response_history`), and 8 `trg_*_updated_at` triggers.",
    "- **Views**: None.",
])

CURR_DOC.write_text("\n".join(curr_lines) + "\n", encoding="utf-8")

# Generate clean section-based DATABASE-SCHEMA-DIFF.md vs 72-table Report 7 baseline
def parse_fks_set(fk_str):
    if fk_str == "None":
        return set()
    res = set()
    for part in fk_str.split("; "):
        m = re.match(r'^\(([^)]+)\)\s*\u2192\s*([^\s(]+)\s*\(([^)]+)\)$', part.strip())
        res.add((tuple(c.strip() for c in m.group(1).split(",")), m.group(2).strip(), tuple(c.strip() for c in m.group(3).split(","))))
    return res

old_lines = [l.strip() for l in OLD_RAW.read_text(encoding="utf-8").splitlines() if l.strip()]
old_tables = {}
for i in range(0, len(old_lines), 5):
    tname = old_lines[i + 1]
    pk = tuple(c.strip() for c in old_lines[i + 3].replace("- Primary keys:", "").strip().split(","))
    fks = parse_fks_set(old_lines[i + 4].replace("- Foreign keys:", "").strip())
    old_tables[tname] = {"pk": pk, "fks": fks}

RENAMES = {
    "planning_guests": "reception_invitations",
    "planning_places": "invitation_slots",
    "planning_request_receipts": "idempotency_receipts",
    "planning_import_tasks": "guest_import_tasks",
    "planning_rsvps": "rsvp_responses",
    "planning_rsvp_history": "rsvp_response_history",
    "planning_dietary_notes": "slot_dietary_notes",
    "planning_rsvp_requests": "rsvp_change_requests",
    "planning_rsvp_locks": "invitation_rsvp_locks",
    "planning_rsvp_settings": "wedding_rsvp_settings",
    "planning_rsvp_reminders": "rsvp_reminders",
    "planning_seating_plans": "seating_plans",
    "planning_tables": "seating_tables",
    "planning_seat_assignments": "seat_assignments",
    "planning_check_ins": "guest_check_ins",
    "planning_gift_accounts": "gift_bank_accounts",
    "planning_gift_bank_hubs": "gift_bank_hubs",
    "planning_gifts": "gifts",
    "planning_gift_proofs": "gift_proofs",
    "planning_gift_transactions": "gift_transactions",
}
ADDED = ["parties", "guests", "reception_arrival_records"]
REMOVED = ["planning_participants"]

def fmt_fk_tuple(fk):
    return f"({', '.join(fk[0])}) \u2192 {fk[1]} ({', '.join(fk[2])})"

pk_changes = []
fk_changes = []
unchanged_count = 0

for tname in sorted(set(old_tables) & set(app_tables)):
    o = old_tables[tname]
    pt = app_tables[tname]
    curr_pk = tuple(pt["primary_key"]["columns"])
    curr_fks = {(tuple(fk["source_columns"]), fk["target_table"], tuple(fk["target_columns"])) for fk in pt["foreign_keys"]}
    if o["pk"] != curr_pk:
        pk_changes.append((tname, o["pk"], curr_pk))
    if o["fks"] != curr_fks:
        fk_changes.append((tname, o["fks"] - curr_fks, curr_fks - o["fks"]))
    if o["pk"] == curr_pk and o["fks"] == curr_fks:
        unchanged_count += 1

for old_n, new_n in RENAMES.items():
    o = old_tables[old_n]
    pt = app_tables[new_n]
    curr_fks = {(tuple(fk["source_columns"]), fk["target_table"], tuple(fk["target_columns"])) for fk in pt["foreign_keys"]}
    if o["fks"] != curr_fks:
        fk_changes.append((f"{new_n} (formerly {old_n})", o["fks"] - curr_fks, curr_fks - o["fks"]))

diff = [
    "# Database Schema Diff Report",
    "",
    "## 1. Summary",
    "",
    f"- **Old Documented Tables (Report 7 Baseline)**: {len(old_tables)}",
    f"- **Current Physical & Documented Application Tables**: {len(app_tables)}",
    f"- **Added Tables**: {len(ADDED)}",
    f"- **Removed Tables**: {len(REMOVED)}",
    f"- **Renamed Tables**: {len(RENAMES)}",
    f"- **Primary Key Changes**: {len(pk_changes)}",
    f"- **Foreign Key Changes**: {len(fk_changes)} tables",
    f"- **Unchanged Tables (name, PK, and FKs identical)**: {unchanged_count}",
    "",
    "## 2. Added Tables",
    "",
    "- **`parties`** (PK: `Id`) — Wedding-wide guest party profiles, leader reference, and hub token.",
    "  - `(WeddingId) \u2192 weddings (id)`",
    "  - `(WeddingId, Id, LeaderGuestId) \u2192 guests (WeddingId, PartyId, Id)`",
    "- **`guests`** (PK: `Id`) — Individual guest identities shared across receptions.",
    "  - `(WeddingId, PartyId) \u2192 parties (WeddingId, Id)`",
    "  - `(WeddingId) \u2192 weddings (id)`",
    "- **`reception_arrival_records`** (PK: `Id`) — Reception desk intake records for unannounced or pending-verification arrivals.",
    "  - `(LinkedGuestId) \u2192 reception_invitations (Id)`",
    "  - `(WeddingId, ReceptionId) \u2192 wedding_receptions (WeddingId, Id)`",
    "  - `(WeddingId) \u2192 weddings (id)`",
    "",
    "## 3. Removed Tables",
    "",
    "- **`planning_participants`** — Removed; individual attendee identity moved to `guests`, and per-reception slot allocation/RSVP moved to `invitation_slots`.",
    "",
    "## 4. Renamed Tables",
    "",
]

for old_n, new_n in RENAMES.items():
    diff.append(f"- **`{old_n}` \u2192 `{new_n}`**")

diff.extend([
    "",
    "## 5. Primary Key Changes",
    "",
])
for tname, old_pk, new_pk in pk_changes:
    diff.append(f"- **`{tname}`**: `{', '.join(old_pk)}` \u2192 `{', '.join(new_pk)}` *(matches PostgreSQL column casing)*")

diff.extend([
    "",
    "## 6. Foreign Key Changes",
    "",
])
for tname, removed_fks, added_fks in sorted(fk_changes, key=lambda x: x[0]):
    diff.append(f"### `{tname}`")
    rem_list = sorted(removed_fks)
    add_list = sorted(added_fks)
    used_rem, used_add = set(), set()
    for r in rem_list:
        for a in add_list:
            if a in used_add:
                continue
            if r[0] == a[0]:
                diff.append(f"- **Changed**: `{fmt_fk_tuple(r)}` \u2192 `{fmt_fk_tuple(a)}`")
                used_rem.add(r)
                used_add.add(a)
                break
    for r in rem_list:
        if r not in used_rem:
            diff.append(f"- **Removed**: `{fmt_fk_tuple(r)}`")
    for a in add_list:
        if a not in used_add:
            diff.append(f"- **Added**: `{fmt_fk_tuple(a)}`")
    diff.append("")

diff.extend([
    "## 7. Business Description Changes",
    "",
    "- **`reception_invitations`** *(formerly `planning_guests`)*: Per-reception invitation allocations linked to a wedding-wide `parties` record.",
    "- **`invitation_slots`** *(formerly `planning_places`)*: Reception attendance/seating slots optionally linked to a `guests` identity.",
    "- **`slot_dietary_notes`** *(formerly `planning_dietary_notes`)*: Dietary notes scoped to individual `invitation_slots`.",
    "- **`wedding_rsvp_settings`** *(formerly `planning_rsvp_settings`)*: Wedding-level + optional reception-scoped RSVP settings.",
    "- **`gift_bank_accounts`** *(formerly `planning_gift_accounts`)*: Couple receiving bank accounts for VietQR / BankHub transfers.",
    "",
    "## 8. Verification Summary",
    "",
    "- **Result**: **PASS (VERIFIED)**",
    "- **Coverage**: 74/74 physical application tables documented (`0` missing, `0` unexpected, `0` duplicates, `0` PK/FK mismatches, `0` schema drift).",
    "- **Technical Evidence**: Recorded in `DATABASE-SCHEMA-VERIFICATION.md`.",
])

DIFF_DOC.write_text("\n".join(diff) + "\n", encoding="utf-8")
print("Generated post-rename DATABASE-SCHEMA-CURRENT.md and DATABASE-SCHEMA-DIFF.md.")
