import json
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path("InviteMe-Backend")
AUDIT_DIR = ROOT / "docs/audits/2026-12-07"
PHYS_PATH = AUDIT_DIR / "physical-schema.json"
DOC_PATH = AUDIT_DIR / "DATABASE-SCHEMA-CURRENT.md"
DIFF_PATH = AUDIT_DIR / "DATABASE-SCHEMA-DIFF.md"
DISPOSABLE_PHYS_PATH = AUDIT_DIR / "disposable-physical-schema.json"

with open(PHYS_PATH, encoding="utf-8-sig") as f:
    phys = json.load(f)

phys_tables = {t["name"]: t for t in phys["tables"]}
app_tables = {k: v for k, v in phys_tables.items() if k != "__EFMigrationsHistory"}

# 1. Verify DATABASE-SCHEMA-CURRENT.md
doc_text = DOC_PATH.read_text(encoding="utf-8")
row_re = re.compile(r'^\|\s*(\d{2})\s*\|\s*([^|]+?)\s*\|\s*(.+?)\s*\|$', re.M)
rows = row_re.findall(doc_text)

errors = []
doc_table_names = []
for i, (num_str, tname, desc) in enumerate(rows, 1):
    if int(num_str) != i:
        errors.append(f"Numbering mismatch at row {i}: got {num_str}")
    if tname in doc_table_names:
        errors.append(f"Duplicate table in doc: {tname}")
    doc_table_names.append(tname)
    if tname not in app_tables:
        errors.append(f"Unexpected table in doc: {tname}")
        continue

    pt = app_tables[tname]
    # Check PK
    pk_m = re.search(r'- Primary keys:\s*([^<]+)', desc)
    if not pk_m:
        errors.append(f"Missing Primary keys line in {tname}")
    else:
        doc_pk = pk_m.group(1).strip()
        expected_pk = ", ".join(pt["primary_key"]["columns"]) if pt["primary_key"] else "None"
        if doc_pk != expected_pk:
            errors.append(f"PK mismatch on {tname}: doc={doc_pk!r} vs db={expected_pk!r}")

    # Check FKs
    fk_m = re.search(r'- Foreign keys:\s*(.+)$', desc)
    if not fk_m:
        errors.append(f"Missing Foreign keys line in {tname}")
    else:
        doc_fk_str = fk_m.group(1).strip()
        if doc_fk_str == "None":
            doc_fks = set()
        else:
            doc_fks = set()
            for part in doc_fk_str.split("; "):
                m = re.match(r'^\(([^)]+)\)\s*\u2192\s*([^\s(]+)\s*\(([^)]+)\)$', part.strip())
                if not m:
                    errors.append(f"Invalid FK format in {tname}: {part!r}")
                    continue
                src_cols = tuple(c.strip() for c in m.group(1).split(","))
                tgt_tbl = m.group(2).strip()
                tgt_cols = tuple(c.strip() for c in m.group(3).split(","))
                doc_fks.add((src_cols, tgt_tbl, tgt_cols))
                # Verify referenced table and columns exist in physical DB
                if tgt_tbl not in app_tables:
                    errors.append(f"Referenced table missing: {tname} -> {tgt_tbl}")
                else:
                    tgt_col_names = {c["name"] for c in app_tables[tgt_tbl]["columns"]}
                    for tc in tgt_cols:
                        if tc not in tgt_col_names:
                            errors.append(f"Referenced column missing: {tname} -> {tgt_tbl}.{tc}")

        db_fks = {
            (tuple(fk["source_columns"]), fk["target_table"], tuple(fk["target_columns"]))
            for fk in pt["foreign_keys"]
        }
        if doc_fks != db_fks:
            errors.append(f"FK mismatch on {tname}: doc-only={doc_fks - db_fks}, db-only={db_fks - doc_fks}")

missing_tables = sorted(set(app_tables.keys()) - set(doc_table_names))
unexpected_tables = sorted(set(doc_table_names) - set(app_tables.keys()))

print(f"Doc verification: rows={len(rows)}, missing={len(missing_tables)}, unexpected={len(unexpected_tables)}, errors={len(errors)}")
for e in errors[:20]:
    print("  ERROR:", e)

# 2. Disposable PostgreSQL DB drift check
drift_findings = []
if DISPOSABLE_PHYS_PATH.exists():
    with open(DISPOSABLE_PHYS_PATH, encoding="utf-8-sig") as f:
        disp = json.load(f)
    disp_tables = {t["name"]: t for t in disp["tables"]}
    if set(phys_tables.keys()) != set(disp_tables.keys()):
        drift_findings.append(f"Table set differs: live-only={set(phys_tables)-set(disp_tables)}, fresh-only={set(disp_tables)-set(phys_tables)}")
    for tname in sorted(set(phys_tables.keys()) & set(disp_tables.keys())):
        lt, dt = phys_tables[tname], disp_tables[tname]
        l_cols = [(c["name"], c["type"], c["not_null"]) for c in lt["columns"]]
        d_cols = [(c["name"], c["type"], c["not_null"]) for c in dt["columns"]]
        if l_cols != d_cols:
            drift_findings.append(f"Column drift in {tname}: live-only={set(l_cols)-set(d_cols)}, fresh-only={set(d_cols)-set(l_cols)}")
        l_pk = lt["primary_key"]["columns"] if lt["primary_key"] else []
        d_pk = dt["primary_key"]["columns"] if dt["primary_key"] else []
        if l_pk != d_pk:
            drift_findings.append(f"PK drift in {tname}: live={l_pk} vs fresh={d_pk}")
        l_fks = {(tuple(fk["source_columns"]), fk["target_table"], tuple(fk["target_columns"]), fk["delete_rule"]) for fk in lt["foreign_keys"]}
        d_fks = {(tuple(fk["source_columns"]), fk["target_table"], tuple(fk["target_columns"]), fk["delete_rule"]) for fk in dt["foreign_keys"]}
        if l_fks != d_fks:
            drift_findings.append(f"FK drift in {tname}: live-only={l_fks-d_fks}, fresh-only={d_fks-l_fks}")
        l_trgs = {(tr["name"], tr["definition"]) for tr in lt["triggers"]}
        d_trgs = {(tr["name"], tr["definition"]) for tr in dt["triggers"]}
        if l_trgs != d_trgs:
            drift_findings.append(f"Trigger drift in {tname}: live-only={l_trgs-d_trgs}, fresh-only={d_trgs-l_trgs}")
    print(f"Disposable DB drift check: {len(drift_findings)} findings")
    for df in drift_findings[:20]:
        print("  DRIFT:", df)
else:
    print("Disposable DB snapshot not found yet.")

if errors or missing_tables or unexpected_tables or drift_findings:
    sys.exit(1)
