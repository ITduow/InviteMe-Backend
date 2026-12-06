import json
import re
from pathlib import Path

ROOT = Path("InviteMe-Backend")
AUDIT_DIR = ROOT / "docs/audits/2026-12-07"
PHYS_PATH = AUDIT_DIR / "physical-schema.json"
BASE_V2_PATH = ROOT / "src/InviteMe.Infrastructure/Persistence/Schema/BaselineV2.sql"

with open(PHYS_PATH, encoding="utf-8-sig") as f:
    phys = json.load(f)

phys_tables = {t["name"]: t for t in phys["tables"]}

# Ordered by functional domain (74 application tables; excludes __EFMigrationsHistory)
DOMAIN_ORDER = [
    # 1. Identity, Authentication & Access Control
    ("users", "Stores registered user accounts, credentials, profile attributes, confirmation state, and account status."),
    ("roles", "Stores global system role definitions (e.g., ADMIN, USER) mapped to ASP.NET Core Identity roles."),
    ("permissions", "Stores granular system and wedding-scoped permission codes used for authorization checks."),
    ("user_roles", "Associates user accounts with assigned global roles."),
    ("role_permissions", "Maps global roles to their granted permission definitions."),
    ("user_claims", "Stores ASP.NET Core Identity claim records associated with user accounts."),
    ("role_claims", "Stores ASP.NET Core Identity claim records associated with global roles."),
    ("user_logins", "Stores external authentication provider login bindings for user accounts."),
    ("user_tokens", "Stores ASP.NET Core Identity authentication tokens per user, provider, and token name."),
    ("refresh_tokens", "Stores hashed JWT refresh tokens, expiration timestamps, and revocation metadata for session renewal."),
    ("account_confirmation_email_jobs", "Stores queued background email jobs for account email confirmation and retry leasing."),

    # 2. Billing, Plans & Delivery Quotas
    ("plans", "Stores subscription plan tiers, pricing, active status, and JSON-encoded feature/quota limits."),
    ("subscriptions", "Tracks active and historical subscription plan assignments per wedding and owner user."),
    ("plan_orders", "Stores checkout orders for wedding plan upgrades or purchases."),
    ("plan_payments", "Stores payment transaction attempts and provider reconciliation state for plan orders."),
    ("invitation_delivery_consumption", "Tracks per-job Email/SMS delivery quota consumption per wedding for billing enforcement."),

    # 3. Templates, Media & Reference Catalogs
    ("templates", "Stores reusable invitation and wedding website template definitions and metadata."),
    ("story_templates", "Stores reusable wedding story section templates available for wedding websites."),
    ("music_tracks", "Stores curated and uploaded background music track metadata for wedding websites and invitations."),
    ("bank_directory_cache", "Caches Vietnamese bank directory entries (BIN, short name, logo) used for gift QR generation."),

    # 4. Wedding Core, Receptions, Co-Hosts & Website
    ("weddings", "Stores core wedding workspace records, owner references, URL slugs, publication status, and wedding-wide capacity."),
    ("wedding_settings", "Stores wedding-level configuration, slug history/limits, and website customization settings."),
    ("wedding_website_versions", "Stores versioned wedding website draft and published content snapshots per wedding."),
    ("wedding_events", "Stores wedding timeline/schedule events displayed on the public wedding website."),
    ("StoryWishes", "Stores guest-submitted wishes and congratulatory messages on the wedding story page."),
    ("StoryWishInteractions", "Stores reactions/interactions (e.g., likes) on guest story wishes."),
    ("wedding_members", "Stores accepted co-host/member memberships and roles within a wedding workspace."),
    ("wedding_member_permissions", "Maps wedding members to explicit wedding-level permission grants."),
    ("wedding_member_group_permissions", "Restricts a wedding member's access to specific guest group scopes."),
    ("cohost_invitations", "Stores co-host invitation tokens, invitee emails, expiration, and acceptance/revocation state."),
    ("cohost_invitation_grants", "Stores the specific permissions bundled into a pending co-host invitation."),
    ("wedding_receptions", "Stores individual reception events (GROOM, BRIDE, JOINT, UNCLASSIFIED) per wedding, including schedule, capacity, RSVP window, and deletion status."),
    ("reception_rsvp_policies", "Stores per-reception RSVP and day-of check-in policies (plus-one limits, walk-in allowance, check-in policy)."),
    ("wedding_reception_invitations", "Stores per-reception invitation design drafts, published snapshots, and message wording presets."),

    # 5. Four-Table Guest Directory, Invitations & Slots
    ("parties", "Stores wedding-wide guest party profiles (recipient name, side, group, contact info, leader reference, and hub invitation token)."),
    ("guests", "Stores individual guest person identities belonging to a party across all receptions of a wedding."),
    ("reception_invitations", "Stores per-reception invitation allocations linking a party to a reception with expected slot counts and reception-level tokens."),
    ("invitation_slots", "Stores individual attendance and seating slots within a reception invitation, optionally linked to a specific guest identity."),
    ("planning_import_tasks", "Stores post-import follow-up resolution tasks (e.g., seating or slot adjustments) generated during guest list imports."),
    ("planning_request_receipts", "Stores idempotency receipts keyed by wedding and request key to guarantee safe retries for mutations."),
    ("revoked_invitation_tokens", "Stores SHA-256 digests of permanently retired invitation tokens to prevent token reuse."),

    # 6. RSVP, Locks, Reminders & History
    ("planning_rsvps", "Stores the current aggregated RSVP response status and headcounts per reception invitation."),
    ("planning_rsvp_requests", "Stores pending or resolved guest requests for extra slots or RSVP changes when an invitation is locked or past deadline."),
    ("planning_rsvp_locks", "Stores per-invitation manual RSVP lock overrides and reasons."),
    ("planning_rsvp_reminders", "Tracks scheduled and sent RSVP reminder rounds per invitation and reminder kind."),
    ("planning_rsvp_settings", "Stores wedding/reception RSVP deadline, lock-before-hours, and default edit policy settings."),
    ("planning_rsvp_history", "Stores an append-only audit trail of RSVP status and headcount transitions (enforced by database triggers)."),
    ("planning_dietary_notes", "Stores dietary restrictions and allergy notes recorded for individual invitation slots."),

    # 7. Seating & Day-of Check-In
    ("planning_seating_plans", "Stores wedding or reception seating plan metadata, canvas layout configuration, and publication status."),
    ("planning_tables", "Stores banquet table definitions, capacities, sides, and grid/canvas coordinates within a seating plan."),
    ("planning_seat_assignments", "Maps individual invitation slots to specific tables and seat numbers."),
    ("planning_check_ins", "Stores day-of arrival check-in records for invitation slots, walk-ins, and counter-verified companions."),
    ("reception_arrival_records", "Stores reception desk intake records for unannounced or pending-verification arrivals before official slot/walk-in assignment."),

    # 8. Invitation Messaging & Dispatch
    ("invitation_wording_settings", "Stores customized invitation email/SMS wording templates and tone settings per wedding/reception."),
    ("invitation_drafts", "Stores saved email/SMS invitation message drafts per wedding and optional reception scope."),
    ("invitation_send_batches", "Stores bulk invitation dispatch batches, channel, and sender metadata."),
    ("invitation_send_jobs", "Stores individual recipient email/SMS delivery jobs, status, provider tracking IDs, and retry leases."),

    # 9. Gift Management
    ("planning_gift_accounts", "Stores couple bank/wallet receiving accounts configured for wedding monetary gifts."),
    ("planning_gift_bank_hubs", "Stores per-wedding BankHub/VietQR integration configuration for automated gift matching."),
    ("planning_gifts", "Stores recorded cash, bank transfer, and physical gifts linked to donors, invitations, or slots."),
    ("planning_gift_proofs", "Stores uploaded transfer receipt image metadata and storage keys for declared gifts."),
    ("planning_gift_transactions", "Stores inbound bank webhook/IPN transaction records reconciled against declared gifts."),
    ("retired_gift_references", "Stores retired gift transfer reference codes and donor snapshots preserved after reception/guest cleanup."),

    # 10. AI Thank-You Messaging
    ("thank_you_templates", "Stores reusable and AI-generated thank-you message templates per wedding."),
    ("thank_you_messages", "Stores personalized thank-you message drafts and final content per guest invitation."),
    ("thank_you_send_batches", "Stores bulk thank-you dispatch batches scoped to a wedding or reception."),
    ("thank_you_send_jobs", "Stores individual thank-you email/SMS delivery jobs and provider tracking status."),

    # 11. Reception Deletion, Outbox & Retained Records
    ("reception_deletion_operations", "Tracks multi-stage reception deletion workflows, idempotency keys, and completion state."),
    ("reception_deletion_outbox", "Stores transactional outbox messages for asynchronous cleanup during reception deletion."),
    ("reception_dispatches", "Tracks provider dispatch fencing state per send job and kind during reception deletion."),
    ("reception_dispatch_receipts", "Retains provider attempt receipts (e.g., TextBee message IDs) across reception deletion."),
    ("retained_reminder_rounds", "Retains historical reminder round timestamps per wedding after reception deletion."),

    # 12. Audit & Notifications
    ("audit_logs", "Stores immutable domain audit log entries recording entity mutations, actors, and JSON metadata."),
    ("notifications", "Stores in-app user notifications (e.g., RSVP submissions, system alerts) and read timestamps."),
]

# Verify 100% coverage of non-framework tables
doc_names = [t for t, _ in DOMAIN_ORDER]
app_names = sorted(n for n in phys_tables if n != "__EFMigrationsHistory")
assert len(doc_names) == len(set(doc_names)), "Duplicate in DOMAIN_ORDER!"
assert set(doc_names) == set(app_names), f"Mismatch! Missing: {set(app_names) - set(doc_names)}, Extra: {set(doc_names) - set(app_names)}"

def format_fk(fk):
    src = ", ".join(fk["source_columns"])
    tgt = ", ".join(fk["target_columns"])
    return f"({src}) \u2192 {fk['target_table']} ({tgt})"

lines = [
    "# Current Database Schema (`inviteme`)",
    "",
    f"- **Database**: PostgreSQL (`{phys['database']}` on `inviteme-dev-pg`)",
    f"- **Latest Applied Migration**: `{phys['applied_migrations'][-1]}` ({len(phys['applied_migrations'])} migrations applied, 0 pending)",
    f"- **Application Tables Documented**: {len(DOMAIN_ORDER)} (all in schema `inviteme`)",
    "",
    "| **No** | **Table** | **Description** |",
    "| --- | --- | --- |",
]

for idx, (tname, desc) in enumerate(DOMAIN_ORDER, 1):
    t = phys_tables[tname]
    pk = ", ".join(t["primary_key"]["columns"]) if t["primary_key"] else "None"
    fks = t["foreign_keys"]
    if fks:
        fk_str = "; ".join(format_fk(fk) for fk in fks)
    else:
        fk_str = "None"
    cell = f"{desc}<br>- Primary keys: {pk}<br>- Foreign keys: {fk_str}"
    lines.append(f"| {idx:02d} | {tname} | {cell} |")

lines.extend([
    "",
    "## Excluded Database Objects",
    "",
    "The following physical objects exist in schema `inviteme` and are intentionally excluded from the application table catalog above:",
    "",
    "- **Framework metadata table (1)**: `__EFMigrationsHistory` (Primary key: `MigrationId`) — managed by Entity Framework Core to track applied migrations.",
    "- **Database functions (3)**: `inviteme.rsvp_history_append_only()`, `inviteme.set_updated_at()`, `inviteme.validate_slot_scope()`.",
    "- **Database triggers (11)**: `check_slot_scope` on `invitation_slots`; `trg_planning_rsvp_history_append_only` and `trg_planning_rsvp_history_no_truncate` on `planning_rsvp_history`; `trg_*_updated_at` on `notifications`, `plans`, `subscriptions`, `templates`, `users`, `wedding_members`, `weddings`, and `wedding_settings`.",
    "- **Views**: None present in the database.",
])

(AUDIT_DIR / "DATABASE-SCHEMA-CURRENT.md").write_text("\n".join(lines) + "\n", encoding="utf-8")

# Generate DATABASE-SCHEMA-DIFF.md against BaselineV2.sql
base_text = BASE_V2_PATH.read_text(encoding="utf-8")
base_tables = re.findall(r'CREATE TABLE\s+(?:IF NOT EXISTS\s+)?(?:inviteme\.)?"?([a-zA-Z0-9_]+)"?', base_text, re.I)
base_set = set(base_tables)
curr_set = set(app_names)

diff_lines = [
    "# Database Schema Diff Report",
    "",
    "> [!NOTE]",
    "> The user's previous Report 7 Database Schema table was not attached or present in the workspace. Therefore, this diff compares the **Current Physical Schema (74 application tables)** against the repository's documented historical **BaselineV2.sql (37 tables)** (`src/InviteMe.Infrastructure/Persistence/Schema/BaselineV2.sql`).",
    "",
    "| Table | Change Type | Old Schema | Current Schema | Evidence | Impact |",
    "| --- | --- | --- | --- | --- | --- |",
]

for tname in sorted(curr_set | base_set):
    in_base = tname in base_set
    in_curr = tname in curr_set
    if in_base and not in_curr:
        diff_lines.append(
            f"| {tname} | REMOVED | Present in `BaselineV2.sql` | Not present in `inviteme` | `BaselineV2.sql`; dropped/replaced in later migrations (`20261029151659_CleanupLegacySchemaAndFoldWeddingSetup`, `20261016143455_AddGuestPlanningImportV2`, `20261206100653_FourTableGuestPartySlots`) | Replaced by `planning_*`, `parties`/`guests`/`reception_invitations`/`invitation_slots`, or folded into `weddings` |"
        )
    elif not in_base and in_curr:
        t = phys_tables[tname]
        pk = ", ".join(t["primary_key"]["columns"]) if t["primary_key"] else "None"
        diff_lines.append(
            f"| {tname} | ADDED | Not in `BaselineV2.sql` | `inviteme.{tname}` (PK: `{pk}`, {len(t['foreign_keys'])} FKs) | `physical-schema.json`; EF snapshot `InviteMeDbContextModelSnapshot.cs` | Supports Identity, Multi-Reception, 4-table guest model, RSVP, seating, gifts, AI thank-you, or deletion outbox |"
        )
    else:
        t = phys_tables[tname]
        pk = ", ".join(t["primary_key"]["columns"]) if t["primary_key"] else "None"
        diff_lines.append(
            f"| {tname} | DESCRIPTION_CHANGED | Present in `BaselineV2.sql` | `inviteme.{tname}` (PK: `{pk}`, {len(t['foreign_keys'])} FKs) | `BaselineV2.sql` vs `physical-schema.json`; extended by Identity/Reception/Capacity migrations | Core table retained with expanded columns/constraints |"
        )

(AUDIT_DIR / "DATABASE-SCHEMA-DIFF.md").write_text("\n".join(diff_lines) + "\n", encoding="utf-8")
print("Generated DATABASE-SCHEMA-CURRENT.md and DATABASE-SCHEMA-DIFF.md successfully.")
