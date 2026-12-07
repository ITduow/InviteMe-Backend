import json
import re
from pathlib import Path

ROOT = Path("InviteMe-Backend")
PHYS_PATH = ROOT / "docs/audits/2026-12-07/physical-schema.json"
SNAP_PATH = ROOT / "src/InviteMe.Infrastructure/Persistence/Migrations/InviteMeDbContextModelSnapshot.cs"
BASE_V2_PATH = ROOT / "src/InviteMe.Infrastructure/Persistence/Schema/BaselineV2.sql"

with open(PHYS_PATH, encoding="utf-8-sig") as f:
    phys = json.load(f)

phys_tables = {t["name"]: t for t in phys["tables"]}

# Parse InviteMeDbContextModelSnapshot.cs cleanly using brace matching
snap_text = SNAP_PATH.read_text(encoding="utf-8")

def extract_entity_blocks(text):
    blocks = []
    pattern = re.compile(r'modelBuilder\.Entity\("([^"]+)",\s*b\s*=>\s*\{')
    pos = 0
    while True:
        m = pattern.search(text, pos)
        if not m:
            break
        ename = m.group(1)
        start = m.end()
        depth = 1
        i = start
        in_str = False
        esc = False
        while i < len(text) and depth > 0:
            ch = text[i]
            if esc:
                esc = False
            elif ch == "\\" and in_str:
                esc = True
            elif ch == '"':
                in_str = not in_str
            elif not in_str:
                if ch == "{":
                    depth += 1
                elif ch == "}":
                    depth -= 1
            i += 1
        blocks.append((ename, text[start:i-1]))
        pos = i
    return blocks

all_blocks = extract_entity_blocks(snap_text)
ef_entities = {}
for ename, body in all_blocks:
    if ename not in ef_entities:
        ef_entities[ename] = {"table": None, "schema": "inviteme", "props": {}, "pk": None, "fks": []}
    info = ef_entities[ename]
    # Table mapping
    m_table = re.search(r'b\.ToTable\("([^"]+)"(?:,\s*"([^"]+)")?', body)
    if m_table:
        info["table"] = m_table.group(1)
        if m_table.group(2):
            info["schema"] = m_table.group(2)
    # Properties: b.Property<...>("PropName") ... .HasColumnName("col_name")
    for pm in re.finditer(r'b\.Property<[^>]+>\("([^"]+)"\)(.*?);', body, re.S):
        pname = pm.group(1)
        pchain = pm.group(2)
        cm = re.search(r'\.HasColumnName\("([^"]+)"\)', pchain)
        info["props"][pname] = cm.group(1) if cm else pname
    # Primary key
    km = re.search(r'b\.HasKey\(([^)]+)\)', body)
    if km:
        info["pk"] = re.findall(r'"([^"]+)"', km.group(1))
    # Foreign keys
    for fm in re.finditer(r'b\.HasOne\("([^"]+)"[^;]*?;', body, re.S):
        fchain = fm.group(0)
        target_entity = fm.group(1)
        fk_m = re.search(r'\.HasForeignKey\(([^)]+)\)', fchain)
        pk_m = re.search(r'\.HasPrincipalKey\(([^)]+)\)', fchain)
        cn_m = re.search(r'\.HasConstraintName\("([^"]+)"\)', fchain)
        del_m = re.search(r'\.OnDelete\(DeleteBehavior\.(\w+)\)', fchain)
        if fk_m:
            info["fks"].append({
                "target_entity": target_entity,
                "fk_props": re.findall(r'"([^"]+)"', fk_m.group(1)),
                "pk_props": re.findall(r'"([^"]+)"', pk_m.group(1)) if pk_m else None,
                "constraint_name": cn_m.group(1) if cn_m else None,
                "on_delete": del_m.group(1) if del_m else None,
            })

ef_tables = {}
for ename, info in ef_entities.items():
    if info["table"]:
        ef_tables.setdefault(info["table"], []).append((ename, info))

phys_names = set(phys_tables.keys())
ef_names = set(ef_tables.keys())

print("=== TABLE COMPARISON (Physical vs EF Snapshot) ===")
print("Physical count:", len(phys_names))
print("EF mapped table count:", len(ef_names))
print("In physical only:", sorted(phys_names - ef_names))
print("In EF only:", sorted(ef_names - phys_names))

# Cross-validate PKs and FKs
pk_mismatches = []
fk_mismatches = []

for tname in sorted(ef_names & phys_names):
    pt = phys_tables[tname]
    phys_pk = pt["primary_key"]["columns"] if pt["primary_key"] else []
    # Find primary entity (or shared table)
    for ename, einfo in ef_tables[tname]:
        if einfo["pk"] is not None:
            ef_pk_cols = [einfo["props"].get(p, p) for p in einfo["pk"]]
            if ef_pk_cols != phys_pk:
                pk_mismatches.append((tname, ename, ef_pk_cols, phys_pk))
        # Compare FKs
        for fk in einfo["fks"]:
            target_info = ef_entities.get(fk["target_entity"], {})
            target_table = target_info.get("table")
            src_cols = [einfo["props"].get(p, p) for p in fk["fk_props"]]
            if fk["pk_props"]:
                tgt_cols = [target_info["props"].get(p, p) for p in fk["pk_props"]]
            else:
                tgt_pk = target_info.get("pk") or []
                tgt_cols = [target_info["props"].get(p, p) for p in tgt_pk]
            # Look for matching physical FK
            matched = [
                pfk for pfk in pt["foreign_keys"]
                if pfk["source_columns"] == src_cols and pfk["target_table"] == target_table and pfk["target_columns"] == tgt_cols
            ]
            if not matched:
                fk_mismatches.append(("IN_EF_NOT_DB", tname, src_cols, target_table, tgt_cols, fk["constraint_name"]))

    # Also check physical FKs not in EF
    ef_fk_sigs = set()
    for ename, einfo in ef_tables[tname]:
        for fk in einfo["fks"]:
            target_info = ef_entities.get(fk["target_entity"], {})
            target_table = target_info.get("table")
            src_cols = tuple(einfo["props"].get(p, p) for p in fk["fk_props"])
            if fk["pk_props"]:
                tgt_cols = tuple(target_info["props"].get(p, p) for p in fk["pk_props"])
            else:
                tgt_pk = target_info.get("pk") or []
                tgt_cols = tuple(target_info["props"].get(p, p) for p in tgt_pk)
            ef_fk_sigs.add((src_cols, target_table, tgt_cols))
    for pfk in pt["foreign_keys"]:
        sig = (tuple(pfk["source_columns"]), pfk["target_table"], tuple(pfk["target_columns"]))
        if sig not in ef_fk_sigs:
            fk_mismatches.append(("IN_DB_NOT_EF", tname, pfk["source_columns"], pfk["target_table"], pfk["target_columns"], pfk["name"]))

print("\n=== PK MISMATCHES ===", len(pk_mismatches))
for m in pk_mismatches:
    print(" ", m)

print("\n=== FK MISMATCHES ===", len(fk_mismatches))
for m in fk_mismatches:
    print(" ", m)

# Parse BaselineV2.sql
base_text = BASE_V2_PATH.read_text(encoding="utf-8")
base_tables = re.findall(r'CREATE TABLE\s+(?:IF NOT EXISTS\s+)?(?:inviteme\.)?"?([a-zA-Z0-9_]+)"?', base_text, re.I)
print("\n=== BASELINE V2 COMPARISON ===")
print("BaselineV2 table count:", len(base_tables), base_tables[:10])
print("Removed since BaselineV2:", sorted(set(base_tables) - phys_names))
print("Added since BaselineV2 count:", len(phys_names - set(base_tables)))
