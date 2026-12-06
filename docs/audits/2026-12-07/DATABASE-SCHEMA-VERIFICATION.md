# Database Schema Audit & Verification Report (Post-Rename)

## 1. Baseline Environment
- **Repository**: `InviteMe-Backend` (branch `invite-me-finalize-version`, commit `5bc4171`)
- **Target Database**: PostgreSQL (`InviteMe` on local Docker container `inviteme-dev-pg`, port `5432`)
- **Latest Applied Migration**: `20261206210256_RenamePlanningTablesAndColumn`
- **Total Applied Migrations**: `101`
- **Pending Migrations / EF Model Changes**: `0`

## 2. Verification Summary Metrics
- **Old documented table count (Report 7 baseline)**: `72`
- **Current physical tables in schema `inviteme`**: `75` (`74` application tables + `1` framework metadata table `__EFMigrationsHistory`)
- **Current documented application tables**: `74` ([DATABASE-SCHEMA-CURRENT.md](file:///C:/Project/CapstoneBE/InviteMe-Backend/docs/audits/2026-12-07/DATABASE-SCHEMA-CURRENT.md))
- **Total primary key constraints**: `75` (`74` application + `1` `__EFMigrationsHistory`)
- **Total foreign key constraints**: `143`
- **Missing / Unexpected / Duplicate tables**: `0` / `0` / `0`
- **Primary key / Foreign key mismatches (Doc vs Live PostgreSQL)**: `0` / `0`
- **Schema drift findings (Live DB vs Fresh 101-Migration Disposable DB)**: `0`
- **Final Verification Result**: **PASS (VERIFIED)**

## 3. Verification Evidence
- **Post-Rename Physical Snapshot**: [physical-schema-post-rename.json](file:///C:/Project/CapstoneBE/InviteMe-Backend/docs/audits/2026-12-07/physical-schema-post-rename.json)
- **Markdown Doc Verification**: `rows=74, doc=74, missing=0, unexpected=0, errors=0` (all 74 tables, 74 PKs, and 143 FKs including `fk_party_leader` verified against PostgreSQL catalog).
- **Fresh Disposable DB Drift Check**: Applied all `101` migrations from scratch into `inviteme_audit_drift_check` and compared columns, types, nullability, PKs, FKs, delete rules, and triggers against live `InviteMe` DB: `0` drift findings.
