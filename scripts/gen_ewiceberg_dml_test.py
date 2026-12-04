"""Generates test/verify_ewiceberg_dml.test: row-level DELETE / UPDATE through ewiceberg.

Two routes, both engineered-wood's IcebergTable.DeleteAsync / UpdateAsync (#1107): the predicate route (the host hands
over a predicate and SET values it renders exactly) and the rowid route (DuckDB evaluates the statement and hands over
the identifier-field values of the matching rows). The expected row counts come from running the same statements on a
local DuckDB table here.
usage: <python with duckdb 2.0.1> -I scripts/gen_ewiceberg_dml_test.py <repo root>
"""
import sys

import duckdb

root = sys.argv[1]
base = open(root + '/test/verify_ewiceberg.test', encoding='utf-8').read()
# the rig's setup (extensions, secret, the DuckDB iceberg catalog), verbatim from the read/write suite
setup_end = base.index('statement ok' + chr(10) + 'CREATE SCHEMA IF NOT EXISTS ice.ews;')
setup = base[base.index('require fabricator'):setup_end]
TAB = chr(9)

SRC = ("CREATE TABLE src AS SELECT i AS id, CASE i % 3 WHEN 0 THEN 'a' WHEN 1 THEN 'b' ELSE 'c' END AS grp, "
       "i * 10 AS v, (i * 1.25)::DECIMAL(18,2) AS amt, 'name' || i AS s, DATE '2024-01-01' + i::INT AS d "
       "FROM range(1, 301) r(i)")
STEPS = [
    ("a DELETE that matches every row of the first file (removed whole, counted by us)", "DELETE FROM {t} WHERE id <= 100"),
    ("a DELETE of some rows of one file", "DELETE FROM {t} WHERE grp = 'a' AND id < 200"),
    ("an UPDATE with integer arithmetic", "UPDATE {t} SET v = v + 1 WHERE grp = 'b'"),
    ("an UPDATE of two columns, a string and a decimal", "UPDATE {t} SET s = 'changed', amt = 9.99 WHERE id IN (149, 250)"),
    ("an UPDATE of a date", "UPDATE {t} SET d = DATE '2030-01-01' WHERE id = 299"),
    ("a DELETE on a date range", "DELETE FROM {t} WHERE d BETWEEN DATE '2024-08-27' AND DATE '2024-10-01'"),
    ("a DELETE that matches nothing (still a snapshot)", "DELETE FROM {t} WHERE s = 'nope'"),
    ("an UPDATE whose rows move to another group", "UPDATE {t} SET grp = 'z', v = v * 2 WHERE amt > 300 AND grp <> 'a'"),
    ("a DELETE with OR", "DELETE FROM {t} WHERE id IN (101, 102, 103) OR grp = 'z'"),
    ("an UPDATE to NULL (a row every earlier statement left)", "UPDATE {t} SET amt = NULL, s = NULL WHERE id = 149"),
    # the rowid route: what the host cannot hand over exactly, by the identifier field id
    ("rowid route: a DELETE with a function", "DELETE FROM {t} WHERE id % 7 = 0"),
    ("rowid route: an UPDATE with a function", "UPDATE {t} SET s = upper(s) WHERE id % 5 = 1"),
    ("rowid route: an UPDATE with a value per row, two columns",
     "UPDATE {t} SET v = v + id, amt = amt * 2 WHERE id % 4 = 3"),
]
VARIANTS = [
    ('v2_cow', "format_version = '2', identifier_fields = 'id'"),
    ('v2_mor', "format_version = '2', identifier_fields = 'id', \"write.delete.mode\" = 'merge-on-read', "
               "\"write.update.mode\" = 'merge-on-read', \"write.merge.mode\" = 'merge-on-read'"),
    ('v3_cow', "format_version = '3', identifier_fields = 'id'"),
    ('v3_mor', "format_version = '3', identifier_fields = 'id', \"write.delete.mode\" = 'merge-on-read', "
               "\"write.update.mode\" = 'merge-on-read', \"write.merge.mode\" = 'merge-on-read'"),
]

truth = duckdb.connect()
truth.execute(SRC)
truth.execute("CREATE TABLE t AS SELECT * FROM src")
counts = [truth.execute(sql.format(t='t')).fetchone()[0] for _, sql in STEPS]
# RETURNING (the rowid route): every returned value as text, so the expected rows are DuckDB's own rendering
RET_STEPS = [
    ("RETURNING: a DELETE", "DELETE FROM {t} WHERE id % 11 = 0 RETURNING id, grp, v, amt::VARCHAR, s, d::VARCHAR"),
    ("RETURNING: an UPDATE (every column back, the new values)",
     "UPDATE {t} SET v = v + 5, s = s || '+' WHERE id % 13 = 0 RETURNING id, grp, v, amt::VARCHAR, s, d::VARCHAR"),
    ("RETURNING: an INSERT", "INSERT INTO {t} VALUES (1001, 'q', 1, 1.25, 'new', DATE '2025-01-01') "
                            "RETURNING id, grp, v, amt::VARCHAR, s, d::VARCHAR"),
]


def rendered(rows):
    out = []
    for row in rows:
        out.append(chr(9).join('NULL' if v is None else str(v) for v in row))
    return sorted(out)


ret_rows = [rendered(truth.execute(sql.format(t='t')).fetchall()) for _, sql in RET_STEPS]
# MERGE INTO with two or more writing actions: ONE engineered-wood MERGE, so ONE snapshot (capability merge_single_commit)
MERGE_STEPS = [
    ("MERGE INTO: an UPDATE, a DELETE and an INSERT action, one snapshot",
     "MERGE INTO {t} USING (SELECT id + k AS id, (id + k) % 2 AS odd FROM (SELECT id FROM {t} WHERE id % 9 = 0) "
     "CROSS JOIN (VALUES (0), (1000)) ks(k)) src ON {t}.id = src.id "
     "WHEN MATCHED AND src.odd = 1 THEN DELETE "
     "WHEN MATCHED THEN UPDATE SET v = -v, s = s || '!' "
     "WHEN NOT MATCHED THEN INSERT (id, grp, v, amt, s, d) VALUES (src.id, 'n', src.id, 0.5, 'ins', DATE '2026-01-01')"),
    ("MERGE INTO: a DELETE, two UPDATEs with different columns, one of them NOT MATCHED BY SOURCE, one snapshot",
     "MERGE INTO {t} USING (SELECT id FROM {t} WHERE id % 10 = 0) src ON {t}.id = src.id "
     "WHEN MATCHED AND {t}.grp = 'b' THEN DELETE "
     "WHEN MATCHED THEN UPDATE SET amt = 7.77 "
     "WHEN NOT MATCHED BY SOURCE AND {t}.id % 17 = 0 THEN UPDATE SET s = 'orphan', d = DATE '2027-01-01'"),
]
merge_counts = [truth.execute(sql.format(t='t')).fetchone()[0] for _, sql in MERGE_STEPS]
final = truth.execute("SELECT count(*) FROM t").fetchone()[0]
final_lineage = truth.execute("SELECT count(*) FROM t WHERE id <= 300").fetchone()[0]  # rows the lineage table knows

L = []
w = L.append


def same(a, b):
    w("query I")
    w(f"SELECT count(*) FROM ((SELECT * FROM {a} EXCEPT ALL SELECT * FROM {b}) UNION ALL "
      f"(SELECT * FROM {b} EXCEPT ALL SELECT * FROM {a}));")
    w("----")
    w("0")
    w("")


def stmt(sql):
    w("statement ok")
    w(sql + ";")
    w("")


def dml_returning(what, sql, table, truth_table, ice_table, rows):
    w(f"# {what}")
    w("query " + "T" * len(rows[0].split(chr(9))) + " rowsort")
    w(sql.format(t=table) + ";")
    w("----")
    for r in rows:
        w(r)
    w("")
    stmt(sql.format(t=truth_table))
    same(table, truth_table)
    same(ice_table, truth_table)


def snapshots_before(ice_table):
    stmt(f"SET VARIABLE snaps_before = (SELECT count(*) FROM iceberg_snapshots('{ice_table}'))")


def snapshots_added(ice_table, n, what):
    w(f"# {what}")
    w("query I")
    w(f"SELECT count(*) - getvariable('snaps_before') FROM iceberg_snapshots('{ice_table}');")
    w("----")
    w(str(n))
    w("")


def dml(what, sql, table, truth_table, ice_table, count):
    w(f"# {what}")
    w("query I")
    w(sql.format(t=table) + ";")
    w("----")
    w(str(count))
    w("")
    stmt(sql.format(t=truth_table))
    same(table, truth_table)
    same(ice_table, truth_table)


w("# name: test/verify_ewiceberg_dml.test")
w("# description: EXPERIMENT (docs/iceberg-provider.md §0d-§0f): row-level DELETE and UPDATE through `ewiceberg`, i.e.")
w("#              engineered-wood's IcebergTable.DeleteAsync / UpdateAsync (#1107), on format v2 and v3, copy-on-write")
w("#              and merge-on-read (deletion vectors in v3, position-delete files in v2), by both routes: a predicate")
w("#              the host hands over exactly, and the rowid route by the table's identifier fields for everything")
w("#              else (DuckDB evaluates the statement, the keys of the matching rows become the filter). After every")
w("#              statement the table equals a local DuckDB table that ran the same statement, read through ewiceberg")
w("#              AND through DuckDB's own iceberg extension (so DuckDB reads the delete files engineered-wood wrote);")
w("#              in v3 every surviving row keeps its _row_id. A MERGE INTO with two or more writing actions is ONE")
w("#              snapshot (one engineered-wood MERGE, §0f). GENERATED by scripts/gen_ewiceberg_dml_test.py (the")
w("#              counts are DuckDB's). Needs what verify_ewiceberg.test needs (the iceberg rig, an -IncludeIceberg")
w("#              payload, network for DuckDB's extensions, FABRICATOR_EWICEBERG=1). Re-runnable: tables are dropped first.")
w("# group: [fabricator]")
w("")
w(setup.rstrip() + "\n")
stmt("CREATE SCHEMA IF NOT EXISTS ice.ewdml")
stmt("ATTACH 'warehouse' AS ew (TYPE fabricator, PROVIDER 'ewiceberg', endpoint 'http://localhost:8181')")
stmt(SRC)
for name, opts in VARIANTS:
    t = f"ew.ewdml.t_{name}"
    tr = f"truth_{name}"
    w("# " + "-" * 105)
    w(f"# {name}: {opts}")
    w("# " + "-" * 105)
    stmt(f"DROP TABLE IF EXISTS {t}")
    w("# three files, so a DELETE can remove one whole and touch another in part")
    stmt(f"CREATE TABLE {t} WITH ({opts}) AS SELECT * FROM src WHERE id <= 100")
    stmt(f"INSERT INTO {t} SELECT * FROM src WHERE id > 100 AND id <= 200")
    stmt(f"INSERT INTO {t} SELECT * FROM src WHERE id > 200")
    stmt(f"CREATE TABLE {tr} AS SELECT * FROM src")
    if name.startswith('v3'):
        stmt(f"CREATE TABLE lineage_{name} AS SELECT id, _row_id FROM {t}")
    for (what, sql), n in zip(STEPS, counts):
        dml(what, sql, t, tr, f"ice.ewdml.t_{name}", n)
    for (what, sql), rows in zip(RET_STEPS, ret_rows):
        dml_returning(what, sql, t, tr, f"ice.ewdml.t_{name}", rows)
    for (what, sql), n in zip(MERGE_STEPS, merge_counts):
        snapshots_before(f"ice.ewdml.t_{name}")
        dml(what, sql, t, tr, f"ice.ewdml.t_{name}", n)
        snapshots_added(f"ice.ewdml.t_{name}", 1, "one snapshot for the whole MERGE INTO")
    w("query I")
    w(f"SELECT count(*) FROM {t};")
    w("----")
    w(str(final))
    w("")
    if name.startswith('v3'):
        w("# every surviving row keeps the _row_id it had before any statement, updated ones included")
        w("query II")
        w(f"SELECT count(*), count(*) FILTER (WHERE t._row_id IS DISTINCT FROM l._row_id) "
          f"FROM {t} t JOIN lineage_{name} l USING (id);")
        w("----")
        w(f"{final_lineage}{TAB}0")
        w("")

# ---- a compound PRIMARY KEY written as identifier fields; keys Iceberg does not enforce; timestamps
w("# " + "-" * 105)
w("# A compound PRIMARY KEY becomes the identifier fields (a, b); the rowid route by both.")
w("# " + "-" * 105)
KSRC = ("SELECT i % 4 AS a, 'b' || (i // 4) AS b, i AS v, TIMESTAMP '2024-01-01' + INTERVAL (i) HOUR AS ts, "
        "TIMESTAMPTZ '2024-01-01 00:00:00+00' + INTERVAL (i) HOUR AS tz FROM range(0, 40) r(i)")
KSTEPS = [
    ("a function over both key columns", "UPDATE {t} SET v = v * 100 WHERE (a + length(b)) % 3 = 0"),
    ("a DELETE with a function", "DELETE FROM {t} WHERE a * 2 = 2"),
    ("a DELETE on a timestamp range (the predicate route keeps timestamps out)",
     "DELETE FROM {t} WHERE ts >= TIMESTAMP '2024-01-01 10:00:00' AND ts < TIMESTAMP '2024-01-01 20:00:00'"),
    ("an UPDATE of a timestamptz column", "UPDATE {t} SET tz = TIMESTAMPTZ '2030-01-01 12:00:00+00' WHERE a = 3 AND v < 30"),
    ("an UPDATE of a timestamp column without a zone (the source column has the column's own type)",
     "UPDATE {t} SET ts = TIMESTAMP '2030-01-01 12:00:00' WHERE a = 0 AND b = 'b0'"),
]
truth.execute("CREATE TABLE k (a INTEGER, b VARCHAR, v BIGINT, ts TIMESTAMP, tz TIMESTAMPTZ, PRIMARY KEY (a, b))")
truth.execute("INSERT INTO k " + KSRC)
kcounts = [truth.execute(sql.format(t='k')).fetchone()[0] for _, sql in KSTEPS]
kt, ktr = "ew.ewdml.k_comp", "truth_k_comp"
stmt(f"DROP TABLE IF EXISTS {kt}")
stmt(f"CREATE TABLE {kt} (a INTEGER, b VARCHAR, v BIGINT, ts TIMESTAMP, tz TIMESTAMPTZ, PRIMARY KEY (a, b)) "
     f"WITH (format_version = '3', \"write.update.mode\" = 'merge-on-read')")
stmt(f"INSERT INTO {kt} {KSRC}")
stmt(f"CREATE TABLE {ktr} AS {KSRC}")
for (what, sql), n in zip(KSTEPS, kcounts):
    dml(what, sql, kt, ktr, "ice.ewdml.k_comp", n)
KMERGE = ("MERGE INTO {t} USING (SELECT * FROM (VALUES (0, 'b1', 7), (2, 'b2', -1), (9, 'b9', 99)) s(a, b, v)) src "
          "ON {t}.a = src.a AND {t}.b = src.b WHEN MATCHED AND src.v < 0 THEN DELETE "
          "WHEN MATCHED THEN UPDATE SET v = src.v WHEN NOT MATCHED THEN INSERT (a, b, v) VALUES (src.a, src.b, src.v) "
          "RETURNING merge_action, a, b, v")
kmerge_rows = rendered(truth.execute(KMERGE.format(t='k')).fetchall())
dml_returning("RETURNING: a MERGE INTO by the compound key (update, delete, insert)", KMERGE, kt, ktr,
              "ice.ewdml.k_comp", kmerge_rows)
w("# Iceberg does not enforce identifier fields: a statement whose keys name more rows than it selected is refused,")
w("# with nothing changed")
stmt(f"INSERT INTO {kt} VALUES (0, 'b0', -1, TIMESTAMP '2024-02-01', TIMESTAMPTZ '2024-02-01 00:00:00+00')")
w("statement error")
w(f"DELETE FROM {kt} WHERE v % 2 = 0 AND a = 0;")
w("----")
w("do not identify its rows")
w("")
w("statement error")
w(f"UPDATE {kt} SET v = v + 1 WHERE upper(b) = 'B0' AND a = 0;")
w("----")
w("do not identify its rows")
w("")
w("query I")
w(f"SELECT count(*) FROM {kt} WHERE a = 0 AND b = 'b0';")
w("----")
w("2")
w("")

# ---- MERGE INTO as one change: what it refuses, a user's transaction, inserts only
w("# " + "-" * 105)
w("# MERGE INTO with two or more writing actions is ONE engineered-wood MERGE in an autocommit statement.")
w("# " + "-" * 105)
mt, mi = "ew.ewdml.t_merge", "ice.ewdml.t_merge"
stmt(f"DROP TABLE IF EXISTS {mt}")
stmt(f"CREATE TABLE {mt} (id INTEGER PRIMARY KEY, v INTEGER, s VARCHAR) WITH (format_version = '3')")
stmt(f"INSERT INTO {mt} SELECT i, i * 10, 's' || i FROM range(1, 21) r(i)")
w("# An INSERT whose key a row already holds (ON is not the key) cannot be one MERGE by the key: refused at the commit,")
w("# and the DELETE of the same statement is not applied either (nothing is written)")
snapshots_before(mi)
w("statement error")
w(f"MERGE INTO {mt} USING (SELECT * FROM (VALUES ('s4', 0), ('none', 5)) src(s2, nid)) src ON {mt}.s = src.s2 "
  f"WHEN MATCHED THEN DELETE WHEN NOT MATCHED THEN INSERT (id, v, s) VALUES (src.nid, 0, 'dup');")
w("----")
w("a row of ewdml.t_merge already holds")
w("")
w("query II")
w(f"SELECT count(*), count(*) FILTER (WHERE s = 's4') FROM {mt};")
w("----")
w(f"20{TAB}1")
w("")
snapshots_added(mi, 0, "and no snapshot")
w("# Two UPDATE actions on different columns and an INSERT, one snapshot")
snapshots_before(mi)
w("query I")
w(f"MERGE INTO {mt} USING (SELECT * FROM (VALUES (1, 1), (2, 2), (30, 3)) src(id, x)) src ON {mt}.id = src.id "
  f"WHEN MATCHED AND src.x = 1 THEN UPDATE SET v = -1 WHEN MATCHED THEN UPDATE SET s = 'two' "
  f"WHEN NOT MATCHED THEN INSERT (id, v, s) VALUES (src.id, src.x, 'ins');")
w("----")
w("3")
w("")
w("query III")
w(f"SELECT id, v, s FROM {mi} WHERE id IN (1, 2, 30) ORDER BY id;")
w("----")
w(f"1{TAB}-1{TAB}s1")
w(f"2{TAB}20{TAB}two")
w(f"30{TAB}3{TAB}ins")
w("")
snapshots_added(mi, 1, "one snapshot")
w("# Two INSERT actions alone: one append")
snapshots_before(mi)
w("query I")
w(f"MERGE INTO {mt} USING (SELECT * FROM (VALUES (70, 1), (71, 2)) src(id, x)) src ON {mt}.id = src.id "
  f"WHEN NOT MATCHED AND src.x = 1 THEN INSERT (id, v, s) VALUES (src.id, src.x, 'one') "
  f"WHEN NOT MATCHED THEN INSERT (id, v, s) VALUES (src.id, src.x, 'two');")
w("----")
w("2")
w("")
snapshots_added(mi, 1, "one snapshot")
w("# In a user's transaction the actions still commit one by one (the statements after the MERGE read its rows):")
w("# two snapshots here, the result the same")
snapshots_before(mi)
stmt("BEGIN")
w("query I")
w(f"MERGE INTO {mt} USING (SELECT * FROM (VALUES (6, 1), (60, 6)) src(id, x)) src ON {mt}.id = src.id "
  f"WHEN MATCHED THEN UPDATE SET v = src.x WHEN NOT MATCHED THEN INSERT (id, v, s) VALUES (src.id, src.x, 'tx');")
w("----")
w("2")
w("")
w("query I")
w(f"SELECT v FROM {mt} WHERE id IN (6, 60) ORDER BY id;")
w("----")
w("1")
w("6")
w("")
stmt("COMMIT")
snapshots_added(mi, 2, "two snapshots")
w("query I")
w(f"SELECT count(*) FROM {mi};")
w("----")
w("24")
w("")

# ---- a value per row for thousands of rows: the MERGE's source, no limit on distinct values
w("# " + "-" * 105)
w("# A value per row for 3000 rows (distinct values in every row) by the rowid route, one MERGE.")
w("# " + "-" * 105)
BSRC = "SELECT i AS id, i * 10 AS v, 'n' || i AS s FROM range(1, 3001) r(i)"
truth.execute("CREATE TABLE big AS " + BSRC)
bcount = truth.execute("UPDATE big SET v = v * 3 + id, s = s || '-' || (id % 97) WHERE id % 1 = 0").fetchone()[0]
stmt("DROP TABLE IF EXISTS ew.ewdml.t_big")
stmt(f"CREATE TABLE ew.ewdml.t_big WITH (format_version = '3', identifier_fields = 'id') AS {BSRC}")
stmt(f"CREATE TABLE truth_big AS {BSRC}")
dml("every row a different value", "UPDATE {t} SET v = v * 3 + id, s = s || '-' || (id % 97) WHERE id % 1 = 0",
    "ew.ewdml.t_big", "truth_big", "ice.ewdml.t_big", bcount)

# ---- without identifier fields the rowid route stays closed
w("# " + "-" * 105)
w("# A table without identifier fields has no row identity: what the host cannot hand over exactly is refused.")
w("# " + "-" * 105)
stmt("DROP TABLE IF EXISTS ew.ewdml.t_noid")
stmt("CREATE TABLE ew.ewdml.t_noid AS SELECT * FROM src WHERE id <= 10")
w("statement error")
w("DELETE FROM ew.ewdml.t_noid WHERE id % 2 = 0;")
w("----")
w("primary key")
w("")
w("statement error")
w("UPDATE ew.ewdml.t_noid SET s = upper(s) WHERE id = 1;")
w("----")
w("primary key")
w("")
w("query I")
w("SELECT count(*) FROM ew.ewdml.t_noid;")
w("----")
w("10")
w("")
w("# the predicate route still serves it")
w("query I")
w("DELETE FROM ew.ewdml.t_noid WHERE id <= 3;")
w("----")
w("3")
w("")

out = root + '/test/verify_ewiceberg_dml.test'
open(out, 'w', encoding='utf-8', newline='\n').write("\n".join(L))
print(out, len(L), 'lines; counts', counts, 'merge', merge_counts, 'final', final, 'k', kcounts, 'big', bcount, 'returning', [len(r) for r in ret_rows], len(kmerge_rows))
