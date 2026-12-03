"""Pruning stress test of engineered-wood's Iceberg planner and reader over EW's corpora (tables other engines wrote).

For every table and snapshot, every primitive top-level column, a handful of the column's own values (min, max and
some between) and the comparisons = <> < <= > >=, plus IS NULL / IS NOT NULL: the count through ewiceberg (the filter
pushed to engineered-wood, which prunes manifests, files and rows) against the same filter over a local copy of the
unfiltered read (nothing pushed). A pruning defect shows as missing rows.

usage: <python with duckdb 2.0.1> -I scripts/ewiceberg_corpus_pushdown.py <loadable> <corpus root> <out.txt>
(about 15,000 checks, a few minutes; docs/iceberg-provider.md §0c)
FABRICATOR_MANAGED_DIR must name a payload published with -IncludeIceberg.
"""
import json
import os
import re
import sys

import duckdb

loadable, root, out = sys.argv[1], sys.argv[2], sys.argv[3]
CORPORA = [("spark", "sp", "db"), ("iceberg-rust", "rs", "db"), ("iceberg-go", "go", "ew")]
OPS = ["=", "<>", "<", "<=", ">", ">="]
SKIP_TYPES = ("STRUCT", "MAP", "VARIANT", "UNION")

con = duckdb.connect(config={"allow_unsigned_extensions": "true"})
con.execute(f"LOAD '{loadable}'")
for corpus, alias, _ in CORPORA:
    info = json.load(open(f"{root}/{corpus}/corpus.json", encoding="utf-8"))
    con.execute(f"ATTACH '{root}/{corpus}/wh' AS {alias} "
                f"(TYPE fabricator, PROVIDER 'ewiceberg', moved_from '{info['warehouse_uri']}')")

lines = []
checks = mismatches = errors = 0


def scalar(sql):
    return con.execute(sql).fetchone()[0]


for corpus, alias, ns in CORPORA:
    tables = [r[0] for r in con.execute(
        "SELECT table_name FROM information_schema.tables WHERE table_catalog = ? ORDER BY 1", [alias]).fetchall()]
    for table in tables:
        meta_dir = f"{root}/{corpus}/wh/{'ew.db' if ns == 'ew' else ns}/{table}/metadata"
        hint = os.path.join(meta_dir, "version-hint.text")
        if os.path.exists(hint):
            cur = "v" + open(hint, encoding="utf-8").read().strip() + ".metadata.json"
        else:
            files = [f for f in os.listdir(meta_dir) if f.endswith(".metadata.json")]
            cur = max(files, key=lambda f: int(re.match(r"^v?(\d+)", f).group(1)))
        meta = json.load(open(os.path.join(meta_dir, cur), encoding="utf-8"))
        snaps = [None] + [s["snapshot-id"] for s in meta.get("snapshots", [])]
        for sid in snaps:
            src = f"{alias}.{ns}.{table}" + ("" if sid is None else f" AT (VERSION => {sid})")
            tag = f"{corpus}.{table}@{sid or 'current'}"
            try:
                con.execute(f"CREATE OR REPLACE TEMP TABLE truth AS SELECT * FROM {src}")
            except Exception as e:
                lines.append(f"ERR {tag} copy: {str(e)[:200]}")
                errors += 1
                continue
            cols = con.execute("SELECT column_name, data_type FROM information_schema.columns "
                               "WHERE table_name = 'truth' AND table_schema = 'main' ORDER BY ordinal_position").fetchall()
            for col, typ in cols:
                if typ.startswith(SKIP_TYPES) or typ.endswith("[]"):
                    continue
                qc = '"' + col.replace('"', '""') + '"'
                # the column's own values as typed SQL literals, built by DuckDB itself
                lits = [r[0] for r in con.execute(
                    f"WITH v AS (SELECT DISTINCT {qc} AS x FROM truth WHERE {qc} IS NOT NULL), "
                    f"o AS (SELECT x, row_number() OVER (ORDER BY x) AS rn, count(*) OVER () AS n FROM v) "
                    f"SELECT '''' || replace(x::VARCHAR, '''', '''''') || '''::' || typeof(x) FROM o "
                    f"WHERE rn IN (1, n, (n + 1) // 2, (n + 3) // 4, (3 * n + 1) // 4) ORDER BY rn").fetchall()]
                preds = [f"{qc} IS NULL", f"{qc} IS NOT NULL"]
                preds += [f"{qc} {op} {lit}" for lit in lits for op in OPS]
                if len(lits) >= 2:
                    preds.append(f"{qc} IN ({lits[0]}, {lits[-1]})")
                for pred in preds:
                    checks += 1
                    try:
                        want = scalar(f"SELECT count(*) FROM truth WHERE {pred}")
                        got = scalar(f"SELECT count(*) FROM {src} WHERE {pred}")
                    except Exception as e:
                        errors += 1
                        lines.append(f"ERR {tag} [{pred}]: {str(e)[:200]}")
                        continue
                    if want != got:
                        mismatches += 1
                        lines.append(f"MISMATCH {tag} [{pred}] truth={want} ew={got}")
summary = f"checks={checks} mismatches={mismatches} errors={errors}"
open(out, "w", encoding="utf-8").write(summary + "\n" + "\n".join(lines) + "\n")
print(summary)
