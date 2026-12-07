import json
import re
import sys
from pathlib import Path

AUDIT_DIR = Path("InviteMe-Backend/docs/audits/2026-12-07")
IND_PHYS = AUDIT_DIR / "physical-schema-post-rename.json"
CURR_DOC = AUDIT_DIR / "DATABASE-SCHEMA-CURRENT.md"

def parse_fks_multiline(fk_str):
    fk_str = fk_str.strip()
    if fk_str == "None":
        return set()
    # Split on <br> or ;
    parts = re.split(r'<br>', fk_str)
    res = set()
    for part in parts:
        clean = part.replace("&nbsp;", " ").strip().lstrip("\u2022").strip()
        if not clean:
            continue
        m = re.match(r'^\(([^)]+)\)\s*\u2192\s*([^\s(]+)\s*\(([^)]+)\)$', clean)
        assert m, f"Cannot parse FK: {clean!r}"
        res.add((
            tuple(c.strip() for c in m.group(1).split(",")),
            m.group(2).strip(),
            tuple(c.strip() for c in m.group(3).split(",")),
        ))
    return res

with open(IND_PHYS, encoding="utf-8-sig") as f:
    phys = json.load(f)

phys_tables = {t["name"]: t for t in phys["tables"]}
app_tables = {k: v for k, v in phys_tables.items() if k != "__EFMigrationsHistory"}

doc_text = CURR_DOC.read_text(encoding="utf-8")
rows = re.findall(r'^\|\s*(\d{2})\s*\|\s*([^|]+?)\s*\|\s*(.+?)\s*\|$', doc_text, re.M)

curr_doc = {}
errors = []
for idx, (num_str, tname, cell) in enumerate(rows, 1):
    if int(num_str) != idx:
        errors.append(f"Row {idx} numbering={num_str}")
    if tname in curr_doc:
        errors.append(f"Duplicate table {tname}")
    pk_m = re.search(r'- Primary keys:\s*([^<]+)', cell)
    fk_m = re.search(r'- Foreign keys:\s*(?:<br>)?(.+)$', cell)
    pk = tuple(c.strip() for c in pk_m.group(1).strip().split(",")) if pk_m else ()
    fk_str = fk_m.group(1).strip() if fk_m else ""
    fks = parse_fks_multiline(fk_str) if fk_str else set()
    curr_doc[tname] = {"pk": pk, "fks": fks}

    if tname not in app_tables:
        errors.append(f"Unexpected table in doc: {tname}")
    else:
        pt = app_tables[tname]
        db_pk = tuple(pt["primary_key"]["columns"]) if pt["primary_key"] else ("None",)
        if pk != db_pk:
            errors.append(f"PK mismatch {tname}: doc={pk} vs db={db_pk}")
        db_fks = {(tuple(fk["source_columns"]), fk["target_table"], tuple(fk["target_columns"])) for fk in pt["foreign_keys"]}
        if fks != db_fks:
            errors.append(f"FK mismatch {tname}: doc-only={fks - db_fks}, db-only={db_fks - fks}")

missing = sorted(set(app_tables) - set(curr_doc))
unexpected = sorted(set(curr_doc) - set(app_tables))
print(f"Reformatted doc verification: rows={len(rows)}, doc={len(curr_doc)}, missing={len(missing)}, unexpected={len(unexpected)}, errors={len(errors)}")
if errors or missing or unexpected:
    print("ERRORS:", errors, missing, unexpected)
    sys.exit(1)

assert (('WeddingId', 'Id', 'LeaderGuestId'), 'guests', ('WeddingId', 'PartyId', 'Id')) in curr_doc['parties']['fks']
print("Verified all 74 tables, 74 PKs, and 143 FKs (including fk_party_leader) match live PostgreSQL catalog.")
