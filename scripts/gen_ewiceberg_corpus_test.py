"""Generates test/verify_ewiceberg_corpus.test: engineered-wood's Iceberg reader (the `ewiceberg` provider) over
engineered-wood's own corpora of tables other engines wrote (Spark 4.1 + Iceberg 1.12, iceberg-rust, iceberg-go), held
to what each writer read back (`expected/<table>.json`) and to DuckDB's iceberg extension.

The expectations come from the corpus files alone, so the suite is regenerated whenever the engineered-wood pin moves
its corpus:  python -I scripts/gen_ewiceberg_corpus_test.py
"""
import hashlib
import json
import os
import re

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CORPUS_REL = "engineered-wood/test/EngineeredWood.Iceberg.Tests/TestData/corpus"
CORPUS = os.path.join(REPO, CORPUS_REL)
OUT = os.path.join(REPO, "test", "verify_ewiceberg_corpus.test")

# (corpus, catalog, namespace as ewiceberg names it, namespace directory)
CORPORA = [("spark", "sp", "db", "db"), ("iceberg-rust", "rs", "db", "db"), ("iceberg-go", "go", "ew", "ew.db")]

# Tables DuckDB 2.0.1's iceberg extension cannot read (measured 2026-12-03); they are held to Spark's rows instead.
#   v1_v2:        "Snapshot ... must have a non-negative 'sequence-number'" (a v1 snapshot in a table upgraded to v2)
#   t_javatypes:  "Invalid union discriminant value: (-2)" (Iceberg Java writes a fixed partition value as bytes,
#                 apache/iceberg#17501, which the manifest's Avro schema does not allow)
#   hivepart, namemap: allow_moved_paths fails on files added with add_files under <table>/src/
#   avro_*, orc_* (added to the corpus with EW #1241/#1243, measured 2026-12-21): "File format 'AVRO' (or 'ORC') not
#                 supported, only supports 'parquet' currently" on any read of a data file; count(*) still answers,
#                 from the manifests
#   namemap_avro: an Avro data file, and allow_moved_paths fails on its add_files path as for namemap
DUCKDB_UNREADABLE = {"v1_v2", "t_javatypes", "hivepart", "namemap",
                     "avro_types", "avro_v2_deletes", "avro_v3", "avro_variant", "namemap_avro",
                     "orc_types", "orc_v2_deletes", "orc_v3"}


def q(s):
    return "'" + s.replace("'", "''") + "'"


def current_metadata(meta_dir):
    hint = os.path.join(meta_dir, "version-hint.text")
    if os.path.exists(hint):
        named = "v" + open(hint, encoding="utf-8").read().strip() + ".metadata.json"
        if os.path.exists(os.path.join(meta_dir, named)):
            return named
    files = [f for f in os.listdir(meta_dir) if f.endswith(".metadata.json") and re.match(r"^v?\d+[.-]", f)]
    return max(files, key=lambda f: int(re.match(r"^v?(\d+)", f).group(1)))


def md5_lines(rows):
    lines = sorted(":".join("NULL" if v is None else str(v) for v in r) for r in rows)
    return hashlib.md5("|".join(lines).encode("utf-8")).hexdigest()


def md5_sql(cols, src):
    parts = ", ".join(f"coalesce({c}::VARCHAR, 'NULL')" for c in cols)
    return f"SELECT md5(string_agg(l, '|' ORDER BY l)) FROM (SELECT concat_ws(':', {parts}) AS l FROM {src})"


def to_duckdb_filter(f):
    f = re.sub(r"(\w+) STARTS WITH '([^']*)'", lambda m: f"{m.group(1)} LIKE '{m.group(2)}%'", f)
    return re.sub(r"X'([0-9A-Fa-f]*)'", lambda m: f"unhex('{m.group(1)}')", f)


def literal(value, iceberg_type):
    """Spark's JSON value as a DuckDB literal of the column's type (nested types recursively), so that its ::VARCHAR
    renders as the ewiceberg column's does."""
    if value is None:
        return "NULL"
    if isinstance(iceberg_type, dict):
        kind = iceberg_type.get("type")
        if kind == "struct":
            fields = iceberg_type["fields"]
            return "struct_pack(" + ", ".join(
                f'"{f["name"]}" := {literal(value.get(f["name"]), f["type"])}' for f in fields) + ")"
        if kind == "list":
            return "[" + ", ".join(literal(v, iceberg_type["element"]) for v in value) + "]"
        if kind == "map":
            kt, vt = iceberg_type["key"], iceberg_type["value"]
            # JSON object keys are text; an int/long key is converted back
            entries = [(int(k) if kt in ("int", "long") else k, v) for k, v in value.items()]
            if not entries:
                return "MAP {}"
            return "MAP {" + ", ".join(f"{literal(k, kt)}: {literal(v, vt)}" for k, v in entries) + "}"
    t = iceberg_type if isinstance(iceberg_type, str) else ""
    if t == "uuid":
        return q(value) + "::UUID"
    if t == "binary" or t.startswith("fixed"):
        return f"from_base64({q(value)})"
    if t == "variant":
        return q(json.dumps(value)) + "::JSON::VARIANT"
    if t in ("timestamp", "timestamp_ns"):
        return q(value) + ("::TIMESTAMP" if t == "timestamp" else "::TIMESTAMP_NS")
    if t in ("timestamptz", "timestamptz_ns"):
        return q(value) + "::TIMESTAMPTZ"
    if t == "date":
        return q(value) + "::DATE"
    if t.startswith("decimal("):
        return q(value) + "::DECIMAL" + t[len("decimal"):].replace(" ", "")
    if t in ("float", "double"):
        return q(str(value)) + ("::FLOAT" if t == "float" else "::DOUBLE")
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, (int, float)):
        return repr(value)
    return q(str(value))


def as_text(expr, iceberg_type):
    """A column as comparable text: a map's order is the file's, so a map is compared as its sorted entries."""
    if isinstance(iceberg_type, dict) and iceberg_type.get("type") == "map":
        return f"list_sort(map_entries({expr}))::VARCHAR"
    return f"{expr}::VARCHAR"


out = []


def emit(*lines):
    out.extend(lines)


def assert_value(sql, kind, value):
    emit(f"query {kind}", sql, "----", str(value), "")


emit("# name: test/verify_ewiceberg_corpus.test",
     "# description: EXPERIMENT (docs/iceberg-provider.md §0c): engineered-wood's Iceberg reader, through the `ewiceberg`",
     "#              provider, over engineered-wood's corpora of tables other engines wrote (Spark 4.1 + Iceberg 1.12,",
     "#              iceberg-rust 0.11, iceberg-go 0.8; under engineered-wood/test/.../TestData/corpus), held to what each",
     "#              writer read back (row counts per snapshot, Spark's filtered rows, metadata and lineage columns) and",
     "#              to DuckDB's iceberg extension on the same tables (every row, every snapshot).",
     "#              GENERATED by scripts/gen_ewiceberg_corpus_test.py from the corpus files; regenerate after an",
     "#              engineered-wood bump. Needs a payload published with `publish-managed.ps1 -IncludeIceberg`, network",
     "#              access (DuckDB's iceberg extension is installed from core) and FABRICATOR_EWICEBERG=1. Run from the",
     "#              repository root (the corpus paths are relative).",
     "# group: [fabricator]", "",
     "require fabricator", "", "require parquet", "", "require json", "",
     "require-env FABRICATOR_EWICEBERG", "",
     "statement ok", "INSTALL avro FROM core;", "", "statement ok", "INSTALL iceberg FROM core;", "",
     "statement ok", "LOAD iceberg;", "")

for corpus, alias, ns, nsdir in CORPORA:
    info = json.load(open(os.path.join(CORPUS, corpus, "corpus.json"), encoding="utf-8"))
    emit("statement ok",
         f"ATTACH {q(CORPUS_REL + '/' + corpus + '/wh')} AS {alias} "
         f"(TYPE fabricator, PROVIDER 'ewiceberg', moved_from {q(info['warehouse_uri'])});", "")

emit("# ═══ 1. Every table is listed ═══", "")
for corpus, alias, ns, nsdir in CORPORA:
    info = json.load(open(os.path.join(CORPUS, corpus, "corpus.json"), encoding="utf-8"))
    assert_value(f"SELECT count(*) FROM information_schema.tables WHERE table_catalog = '{alias}' AND table_schema = '{ns}'",
                 "I", len(info["tables"]))

emit("# ═══ 2. Every snapshot: the writer's row count, and every row equal to DuckDB's ═══", "")
for corpus, alias, ns, nsdir in CORPORA:
    info = json.load(open(os.path.join(CORPUS, corpus, "corpus.json"), encoding="utf-8"))
    for table in info["tables"]:
        tdir = f"{CORPUS_REL}/{corpus}/wh/{nsdir}/{table}"
        meta_dir = os.path.join(CORPUS, corpus, "wh", nsdir, table, "metadata")
        cur = current_metadata(meta_dir)
        meta = json.load(open(os.path.join(meta_dir, cur), encoding="utf-8"))
        stem = cur[: -len(".metadata.json")]
        version = stem[1:] if re.fullmatch(r"v\d+", stem) else stem
        expected = json.load(open(os.path.join(CORPUS, corpus, "expected", table + ".json"), encoding="utf-8"))
        counts = {}
        if corpus == "spark":
            counts = {sid: len(rows) for sid, rows in expected.get("rows_by_snapshot", {}).items() if isinstance(rows, list)}
            if isinstance(expected.get("rows"), list):
                counts["current"] = len(expected["rows"])
        elif corpus == "iceberg-rust":
            counts = {sid: len(s["rows"]) for sid, s in (expected.get("scans") or {}).items()
                      if isinstance(s, dict) and isinstance(s.get("rows"), list)}
        elif isinstance(expected.get("scan"), dict):
            counts["current"] = len(expected["scan"]["rows"])
        emit(f"# {corpus}.{table}", "")
        for sid in ["current"] + [str(s["snapshot-id"]) for s in meta.get("snapshots", [])]:
            at = "" if sid == "current" else f" AT (VERSION => {sid})"
            ew = f"{alias}.{ns}.{table}{at}"
            if sid in counts:
                assert_value(f"SELECT count(*) FROM {ew}", "I", counts[sid])
            if table in DUCKDB_UNREADABLE:
                continue
            snap = "" if sid == "current" else f", snapshot_from_id := {sid}"
            ice = f"iceberg_scan({q(tdir)}, allow_moved_paths := true, version := {q(version)}{snap})"
            assert_value(f"SELECT (SELECT count(*) FROM (SELECT COLUMNS(*)::VARCHAR FROM {ice} EXCEPT ALL "
                         f"SELECT COLUMNS(*)::VARCHAR FROM {ew})), (SELECT count(*) FROM (SELECT COLUMNS(*)::VARCHAR "
                         f"FROM {ew} EXCEPT ALL SELECT COLUMNS(*)::VARCHAR FROM {ice}))", "II", "0\t0")

emit("# ═══ 3. The tables DuckDB cannot read: every row equal to Spark's, at every snapshot ═══", "")
for table in sorted(DUCKDB_UNREADABLE):
    expected = json.load(open(os.path.join(CORPUS, "spark", "expected", table + ".json"), encoding="utf-8"))
    types = {f["name"]: f["type"] for f in expected["schema"]["fields"]}
    targets = [("current", expected["rows"])] + list(expected["rows_by_snapshot"].items())
    for sid, rows in targets:
        if not isinstance(rows, list) or not rows:
            continue
        cols = sorted({k for r in rows for k in r})
        values = ", ".join("(" + ", ".join(literal(r.get(c), types.get(c)) for c in cols) + ")" for r in rows)
        at = "" if sid == "current" else f" AT (VERSION => {sid})"
        sel = ", ".join(as_text(f'"{c}"', types.get(c)) for c in cols)
        vsel = ", ".join(as_text(f"col{i}", types.get(c)) for i, c in enumerate(cols))
        ew = f"(SELECT {sel} FROM sp.db.{table}{at})"
        spark = f"(SELECT {vsel} FROM (VALUES {values}) v({', '.join(f'col{i}' for i in range(len(cols)))}))"
        emit(f"# spark.{table}@{sid}")
        assert_value(f"SELECT (SELECT count(*) FROM (FROM {ew} EXCEPT ALL FROM {spark})), "
                     f"(SELECT count(*) FROM (FROM {spark} EXCEPT ALL FROM {ew}))", "II", "0\t0")

emit("# ═══ 4. Spark's filtered rows (rows_by_filter), at every snapshot: engineered-wood prunes on the files' own",
     "#      bounds and partitions, then evaluates the residual ═══", "")
info = json.load(open(os.path.join(CORPUS, "spark", "corpus.json"), encoding="utf-8"))
for table in info["tables"]:
    expected = json.load(open(os.path.join(CORPUS, "spark", "expected", table + ".json"), encoding="utf-8"))
    for sid, by_filter in expected.get("rows_by_filter", {}).items():
        for flt, rows in by_filter.items():
            if isinstance(rows, list):
                assert_value(f"SELECT count(*) FROM sp.db.{table} AT (VERSION => {sid}) WHERE {to_duckdb_filter(flt)}",
                             "I", len(rows))

emit("# ═══ 5. Metadata and lineage columns as the writer read them back ═══", "")
for table in info["tables"]:
    expected = json.load(open(os.path.join(CORPUS, "spark", "expected", table + ".json"), encoding="utf-8"))
    mc = expected.get("metadata_columns")
    if isinstance(mc, list):
        cols = ["id", "_file", "_pos", "_spec_id"]
        assert_value(md5_sql(cols, f"sp.db.{table}"), "T", md5_lines([[r.get(c) for c in cols] for r in mc]))
    lin = expected.get("lineage")
    if isinstance(lin, list):
        cols = ["id", "_row_id", "_last_updated_sequence_number"]
        assert_value(md5_sql(cols, f"sp.db.{table}"), "T", md5_lines([[r.get(c) for c in cols] for r in lin]))
rust = json.load(open(os.path.join(CORPUS, "iceberg-rust", "corpus.json"), encoding="utf-8"))
for table in rust["tables"]:
    expected = json.load(open(os.path.join(CORPUS, "iceberg-rust", "expected", table + ".json"), encoding="utf-8"))
    for sid, scan in (expected.get("scans") or {}).items():
        if isinstance(scan, dict) and "_row_id" in scan.get("columns", []):
            c = scan["columns"]
            idx = [c.index(n) for n in ("id", "_row_id", "_last_updated_sequence_number")]
            assert_value(md5_sql(["id", "_row_id", "_last_updated_sequence_number"], f"rs.db.{table} AT (VERSION => {sid})"),
                         "T", md5_lines([[r[i] for i in idx] for r in scan["rows"]]))
go = json.load(open(os.path.join(CORPUS, "iceberg-go", "corpus.json"), encoding="utf-8"))
for table in go["tables"]:
    scan = json.load(open(os.path.join(CORPUS, "iceberg-go", "expected", table + ".json"), encoding="utf-8")).get("scan")
    names = [c["name"] for c in scan["columns"]] if isinstance(scan, dict) else []
    if "_row_id" in names:
        idx = [names.index(n) for n in ("id", "_row_id", "_last_updated_sequence_number")]
        assert_value(md5_sql(["id", "_row_id", "_last_updated_sequence_number"], f"go.ew.{table}"),
                     "T", md5_lines([[r[i] for i in idx] for r in scan["rows"]]))

open(OUT, "w", encoding="utf-8", newline="\n").write("\n".join(out).rstrip("\n") + "\n")
print(OUT, sum(1 for line in out if line.startswith("query ")), "queries")
