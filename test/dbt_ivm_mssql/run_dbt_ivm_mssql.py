#!/usr/bin/env python3
"""Drives the dbt test project of the `ivm` materialization over SQL Server (docs/ivm/09-table-function.md §11.5).

A chain of two ivm models over a SQL Server database the driver creates (and drops at the end):
  - sources: `orders`, a system-versioned table created with fabricator's CREATE TABLE ... WITH (system_versioning =
    true, history_table_type = 'clustered columnstore'), and `customers`, captured by CDC (the capture job runs);
  - `sql_seg` (orders joined to customers, grouped by segment and region): a SQL Server target that is itself
    system-versioned (the model's table_options), with its marker row in sql.dbo.ivm_state;
  - `seg_totals` (grouped by segment, over sql_seg's changes read through its history): a DuckDB target.

After every dbt run sql_seg must equal its view over the current sources, both ways. seg_totals must equal its view
over sql_seg AS OF the instant its cursor sealed (a temporal source reads up to min(now, oldest open transaction) - 1 s,
so what sql_seg committed in the second before is read by the next run), and, after a run that starts more than a
second after sql_seg last changed, over sql_seg as it is. The markers must hold the runs the materialization
reported, and each model must have taken the expected path ('R' = replace, 'C' = incremental).

Needs: dbt-duckdb with duckdb 2.0.1 in the running interpreter's environment, FABRICATOR_EXTENSION (the loadable),
FABRICATOR_MANAGED_DIR (a payload published with `publish-managed.ps1 -IncludeIvm`) and MSSQL_TESTDB_DSN (a SqlClient
connection string; its login must be allowed to create a database, enable CDC and read the transaction DMVs). The
database it creates is IvmDbtTest; an earlier one of that name is dropped first. Passwords are never printed.

Exit status 0 = every check passed.
"""

import json
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import time

import duckdb

HERE = pathlib.Path(__file__).resolve().parent
EXT = os.environ["FABRICATOR_EXTENSION"]
ADMIN_DSN = os.environ["MSSQL_TESTDB_DSN"]
DB = "IvmDbtTest"
DSN = re.sub(r"(?i)(Database|Initial Catalog)=[^;]*", "Database=" + DB, ADMIN_DSN)
WORK = pathlib.Path(tempfile.mkdtemp(prefix="dbt_ivm_mssql_")).as_posix()

ENV = dict(os.environ, IVM_DBT_WORK=WORK, IVM_MSSQL_DSN=DSN, FABRICATOR_IVM="1", DBT_LOG_PATH=WORK + "/logs",
           DBT_TARGET_PATH=WORK + "/target")
DBT = shutil.which("dbt", path=str(pathlib.Path(sys.executable).parent)) or shutil.which("dbt")
FAILURES = []
SEAL = 1.5  # seconds: more than the temporal cursor's one-second margin


def mask(text):
    return re.sub(r"(?i)(password|pwd)=[^;'\"]*", r"\1=***", text)


def check(label, ok, detail=""):
    print(("  ok   " if ok else "  FAIL ") + label + (f": {mask(str(detail))}" if detail and not ok else ""))
    if not ok:
        FAILURES.append(label)


def connect(dsn=DSN, alias="sql", work=True):
    con = duckdb.connect(WORK + "/ivm.duckdb" if work else ":memory:",
                         config={"allow_unsigned_extensions": "true"})
    con.execute(f"LOAD '{EXT}'")
    con.execute(f"ATTACH '{dsn}' AS {alias} (TYPE fabricator)")
    return con


def admin(*statements):
    """T-SQL on the server, outside the test database (CREATE / DROP DATABASE)."""
    con = connect(ADMIN_DSN, "adm", work=False)
    try:
        for s in statements:
            con.execute("SELECT fabricator_exec('adm', ?)", [s])
    finally:
        con.close()


def tsql(con, statement):
    con.execute("SELECT fabricator_exec('sql', ?)", [statement])


def scalar(con, sql):
    return con.execute(sql).fetchone()[0]


def dbt(*args, threads=1):
    cmd = [DBT, "--no-use-colors", *args, "--project-dir", str(HERE), "--profiles-dir", str(HERE)]
    env = dict(ENV, IVM_DBT_THREADS=str(threads))
    p = subprocess.run(cmd, env=env, capture_output=True, text=True, encoding="utf-8", errors="replace")
    return p.returncode, p.stdout + p.stderr


def run(label, *args, expect, threads=1, vars_=None):
    """One dbt run; `expect` maps model name -> (op, changed > 0, or None for not checked)."""
    print(f"--- {label}: dbt run {' '.join(args)}")
    extra = ["--vars", json.dumps(vars_)] if vars_ else []
    rc, out = dbt("run", *args, *extra, threads=threads)
    if rc != 0:
        print(mask(out[-4000:]))
    check(f"{label}: dbt exit 0", rc == 0, f"exit {rc}")
    runs = {}
    for m in re.finditer(r"ivm (\S+)\.(\w+)\.(\w+): ([CRN]) run (\d+) base (\S+) changed (\d+) cursor (\{.*\})", out):
        runs[m.group(3)] = {"op": m.group(4), "run": int(m.group(5)),
                            "base": None if m.group(6) == "None" else int(m.group(6)), "changed": int(m.group(7)),
                            "cursor": json.loads(m.group(8))}
    for model, (op, changed) in expect.items():
        got = runs.get(model)
        check(f"{label}: {model} took '{op}'", got is not None and got["op"] == op,
              f"got {None if got is None else {k: v for k, v in got.items() if k != 'cursor'}}")
        if got is not None and changed is not None:
            check(f"{label}: {model} changed rows {'> 0' if changed else '= 0'}",
                  (got["changed"] > 0) == changed, f"got {got['changed']}")
    return runs


TRUTH_A = ("SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total "
           "FROM sql.dbo.orders o JOIN sql.dbo.customers cu ON o.cust = cu.cust GROUP BY ALL")


def truth_b(at=None):
    source = "sql.dbo.sql_seg" + (f" AT (TIMESTAMP => TIMESTAMP_NS '{at}')" if at else "")
    return f"SELECT segment, SUM(n) AS n, SUM(total) AS total FROM {source} GROUP BY segment"


def same(con, label, target, truth):
    extra = scalar(con, f"SELECT count(*) FROM (SELECT * FROM {target} EXCEPT ALL ({truth}))")
    missing = scalar(con, f"SELECT count(*) FROM (({truth}) EXCEPT ALL SELECT * FROM {target})")
    check(label, extra == 0 and missing == 0, f"{extra} rows too many, {missing} missing")


def verify(label, runs, totals_current=False):
    """sql_seg against the current sources; seg_totals against sql_seg at its cursor (and, with totals_current,
    against sql_seg as it is)."""
    con = connect()
    try:
        same(con, f"{label}: sql_seg equals its view", "sql.dbo.sql_seg", TRUTH_A)
        if "seg_totals" in runs:
            at = runs["seg_totals"]["cursor"]["sources"]["sql_seg"].get("time")
            check(f"{label}: seg_totals' cursor is a sealed instant", at is not None, runs["seg_totals"]["cursor"])
            if at is not None:
                same(con, f"{label}: seg_totals equals its view of sql_seg at its cursor", "ivm.main.seg_totals",
                     truth_b(at))
        if totals_current:
            same(con, f"{label}: seg_totals equals its view of sql_seg as it is", "ivm.main.seg_totals", truth_b())
        if "sql_seg" in runs:
            v = scalar(con, "SELECT run FROM sql.dbo.ivm_state WHERE target = 'sql.dbo.sql_seg'")
            check(f"{label}: sql_seg's marker row holds its run", v == runs["sql_seg"]["run"], f"{v}")
        if "seg_totals" in runs:
            v = scalar(con, "SELECT run FROM ivm.main.ivm_state WHERE target = 'ivm.main.seg_totals'")
            check(f"{label}: seg_totals' marker row holds its run", v == runs["seg_totals"]["run"], f"{v}")
    except duckdb.Error as e:
        check(f"{label}: targets readable", False, str(e).splitlines()[0])
    finally:
        con.close()


def verify_cases(label, runs, columns=False):
    """Steps 10-12: the target equals the view recomputed by DuckDB, its marker row holds its run, and (columns=True)
    its columns are spelled as DuckDB spells the view's."""
    truth = ("SELECT \"Kunden Name\", SUM(\"UMSATZ\") AS \"Total\", COUNT(*) AS N, MAX(\"KundenId\") AS Last_Id "
             "FROM sql.dbo.\"Kunden\" WHERE \"Region\" <> 'say \"EU\"' GROUP BY ALL")
    con = connect()
    try:
        same(con, f"{label}: case_names equals its view", "sql.dbo.case_names", truth)
        check(f"{label}: the view has rows", scalar(con, f"SELECT count(*) FROM ({truth})") >= 2)
        if columns:
            names = [r[0] for r in con.execute("DESCRIBE sql.dbo.case_names").fetchall()]
            check(f"{label}: case_names' columns spelled as DuckDB spells them",
                  names == ["Kunden Name", "Total", "N", "Last_Id"], f"{names}")
        if "case_names" in runs:
            v = scalar(con, "SELECT run FROM sql.dbo.ivm_state WHERE target = 'sql.dbo.case_names'")
            check(f"{label}: case_names' marker row holds its run", v == runs["case_names"]["run"], f"{v}")
    except duckdb.Error as e:
        check(f"{label}: case_names readable", False, str(e).splitlines()[0])
    finally:
        con.close()


# Why a loser of a two-runs-at-once round may fail: its compare-and-set on the marker row found another run there (the
# materialization's check), SQL Server chose it as a deadlock victim while both merged the same rows, or (seen
# 2026-12-18 in 8b) both inserted the same NEW key: the loser read the target before the winner committed, took the
# key as not matched, and the target's primary key refused its insert. Each fails the loser's whole transaction, its
# marker write included.
LOSER_REASONS = (r"the committed run of \S+ moved while this run was computed", r"(?i)deadlock",
                 r"2627: Violation of PRIMARY KEY constraint")


def race(label, model, barrier_ms=8000):
    """Two dbt processes run `model` at once: their own DuckDB files, the target, its marker and the state directory
    shared. The model's test hook (IVM_DBT_BARRIER_MS) holds each run after ivm_delta and before its transaction, so
    both compute from the same committed run, and exactly one of them may commit. Returns the winner's run."""
    print(f"--- {label}: two dbt run -s {model} at once")
    procs = []
    for i in (1, 2):
        tag = re.sub(r"\W+", "_", label) + f"_{i}"
        env = dict(ENV, IVM_DBT_THREADS="1", IVM_DBT_DB=f"{WORK}/{tag}.duckdb", DBT_TARGET_PATH=f"{WORK}/target_{tag}",
                   DBT_LOG_PATH=f"{WORK}/logs_{tag}", IVM_DBT_BARRIER_MS=str(barrier_ms))
        cmd = [DBT, "--no-use-colors", "run", "-s", model, "--project-dir", str(HERE), "--profiles-dir", str(HERE)]
        procs.append((time.time(), subprocess.Popen(cmd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                                    text=True, encoding="utf-8", errors="replace")))
    outs, rcs, secs = [], [], []
    for started, p in procs:
        outs.append(p.communicate()[0])
        rcs.append(p.returncode)
        secs.append(time.time() - started)
    computed = [re.search(rf"ivm \S+\.\w+\.{model}: computed ([CRN]) run (\d+) base (\S+)", o) for o in outs]
    print(f"  (exits {rcs}, {secs[0]:.1f} s and {secs[1]:.1f} s; computed from base "
          f"{[c.group(3) if c else None for c in computed]})")
    check(f"{label}: both runs computed their change", all(computed))
    check(f"{label}: both computed from the same committed run",
          all(computed) and computed[0].group(3) == computed[1].group(3))
    check(f"{label}: exactly one run committed", sorted(rc == 0 for rc in rcs) == [False, True], f"exits {rcs}")
    if sorted(rc == 0 for rc in rcs) != [False, True]:
        for o in outs:
            print(mask(o[-3000:]))
        return {}
    winner, loser = (0, 1) if rcs[0] == 0 else (1, 0)
    reason = next((m.group(0) for r in LOSER_REASONS for m in [re.search(r, outs[loser])] if m), None)
    print(f"  (the loser: {reason or mask(outs[loser][-1500:])})")
    check(f"{label}: the loser failed for a reason of the protocol", reason is not None)
    runs = {}
    for m in re.finditer(r"ivm (\S+)\.(\w+)\.(\w+): ([CRN]) run (\d+) base (\S+) changed (\d+) cursor (\{.*\})",
                         outs[winner]):
        runs[m.group(3)] = {"op": m.group(4), "run": int(m.group(5)), "changed": int(m.group(7)),
                            "cursor": json.loads(m.group(8))}
    check(f"{label}: the winner committed its computed run",
          model in runs and computed[winner] and runs[model]["run"] == int(computed[winner].group(2)))
    return runs


def change(*statements, captured=0):
    """DuckDB statements against the test database; `captured` = change-table rows CDC must have captured after
    them (an INSERT or DELETE of customers adds one, an UPDATE two) before the next run may start."""
    con = connect()
    try:
        before = ct_rows(con) if captured else 0
        for s in statements:
            con.execute(s)
        if captured:
            deadline = time.time() + 90
            while ct_rows(con) < before + captured:
                if time.time() > deadline:
                    check("CDC captured the change in time", False, f"{ct_rows(con) - before} of {captured} rows")
                    break
                time.sleep(0.5)
    finally:
        con.close()
    time.sleep(SEAL)


CT_TABLE = None


def ct_rows(con):
    return scalar(con, f"SELECT n FROM fabricator_query('sql', 'SELECT count(*) AS n FROM cdc.{CT_TABLE}')")


def object_identity(con, table):
    return scalar(con, f"SELECT x FROM fabricator_query('sql', 'SELECT CONCAT(object_id, ''@'', "
                       f"CONVERT(varchar(27), create_date, 121)) AS x FROM sys.tables WHERE name = ''{table}''')")


def setup():
    global CT_TABLE
    drop_database()
    admin(f"CREATE DATABASE {DB}", f"ALTER DATABASE {DB} SET ALLOW_SNAPSHOT_ISOLATION ON")
    con = connect()
    try:
        tsql(con, "EXEC sys.sp_cdc_enable_db")
        con.execute("CREATE TABLE sql.dbo.customers (cust INTEGER PRIMARY KEY, segment VARCHAR) "
                    "WITH (varchar_length = 50)")
        con.execute("SELECT * FROM sql.cdc.enable('dbo.customers')")
        con.execute("CREATE TABLE sql.dbo.orders (id INTEGER PRIMARY KEY, cust INTEGER, region VARCHAR, "
                    "amount DECIMAL(18,2)) WITH (system_versioning = true, history_table_type = 'clustered columnstore', "
                    "varchar_length = 20)")
        CT_TABLE = "[" + scalar(con, "SELECT ci FROM fabricator_query('sql', 'SELECT capture_instance AS ci FROM "
                                     "cdc.change_tables WHERE source_object_id = OBJECT_ID(''dbo.customers'')')") + "_CT]"
        con.execute("INSERT INTO sql.dbo.customers VALUES (1, 'retail'), (2, 'corp'), (3, 'retail'), (4, 'gov')")
        con.execute("INSERT INTO sql.dbo.orders VALUES (10, 1, 'eu', 5.50), (11, 2, 'us', 7.25), (12, 3, 'eu', 1.00), "
                    "(13, 4, 'eu', 2.00)")
    finally:
        con.close()
    time.sleep(SEAL)


def drop_database():
    con = connect(ADMIN_DSN, "adm", work=False)
    try:
        exists = scalar(con, f"SELECT n FROM fabricator_query('adm', 'SELECT count(*) AS n FROM sys.databases "
                             f"WHERE name = ''{DB}''')")
    finally:
        con.close()
    if exists:
        # the capture job of a CDC database is removed with sp_cdc_disable_db (retried: it contends with the job)
        con = connect()
        try:
            tsql(con, "DECLARE @t int = 0; WHILE @t < 10 BEGIN SET @t = @t + 1; BEGIN TRY IF EXISTS (SELECT 1 FROM "
                      "sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 1) EXEC sys.sp_cdc_disable_db; "
                      "BREAK; END TRY BEGIN CATCH IF @t >= 10 THROW; WAITFOR DELAY '00:00:01'; END CATCH END")
        finally:
            con.close()
        admin(f"ALTER DATABASE {DB} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", f"DROP DATABASE {DB}")


def main():
    print(f"work dir {WORK}, database {DB}")
    setup()
    rc, out = dbt("deps")
    check("dbt deps", rc == 0, out[-2000:])

    runs = run("1 first run", expect={"sql_seg": ("R", True), "seg_totals": ("R", None)})
    verify("1", runs)
    con = connect()
    try:
        info = con.execute("SELECT * FROM fabricator_query('sql', 'SELECT t.temporal_type, h.name AS hist, i.type_desc "
                           "FROM sys.tables t JOIN sys.tables h ON h.object_id = t.history_table_id "
                           "JOIN sys.indexes i ON i.object_id = h.object_id AND i.index_id = 1 "
                           "WHERE t.name = ''sql_seg''')").fetchall()
        check("1: sql_seg is system-versioned with a columnstore history",
              info == [(2, "sql_seg_history", "CLUSTERED COLUMNSTORE")], info)
        keys = con.execute("SELECT * FROM fabricator_query('sql', 'SELECT c.name, c.max_length FROM sys.index_columns ic "
                           "JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id "
                           "JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id "
                           "WHERE i.object_id = OBJECT_ID(''dbo.sql_seg'') AND i.is_primary_key = 1 "
                           "ORDER BY ic.key_ordinal')").fetchall()
        check("1: sql_seg's primary key is its key, with bounded text columns",
              keys == [("segment", 900), ("region", 900)], keys)
        identity_1 = object_identity(con, "sql_seg")
    finally:
        con.close()

    # what sql_seg committed in the second before seg_totals' run is read now
    time.sleep(SEAL)
    runs = run("1b catch up", expect={"sql_seg": ("C", False), "seg_totals": ("C", None)})
    verify("1b", runs, totals_current=True)

    change("INSERT INTO sql.dbo.orders VALUES (14, 1, 'us', 2.00)",
           "UPDATE sql.dbo.orders SET amount = 6.00 WHERE id = 10",
           "DELETE FROM sql.dbo.orders WHERE id = 11",
           "UPDATE sql.dbo.customers SET segment = 'corp' WHERE cust = 3", captured=2)
    runs = run("2 changes", expect={"sql_seg": ("C", True), "seg_totals": ("C", None)})
    verify("2", runs)
    check("2: sql_seg's run is based on the run before", runs.get("sql_seg", {}).get("base") is not None)
    time.sleep(SEAL)
    runs = run("2b seg_totals catches up", "-s", "seg_totals", expect={"seg_totals": ("C", True)})
    verify("2b", runs, totals_current=True)

    runs = run("3 no change", expect={"sql_seg": ("C", False), "seg_totals": ("C", False)})
    verify("3", runs, totals_current=True)

    # a full refresh of the first model alone: its system-versioned target is KEPT (rows replaced in one
    # transaction), so the second model reads that as changes and stays incremental
    change("INSERT INTO sql.dbo.orders VALUES (15, 4, 'us', 9.00)")
    runs_a = run("4a full refresh of sql_seg", "--full-refresh", "-s", "sql_seg", expect={"sql_seg": ("R", True)})
    con = connect()
    try:
        check("4a: the full refresh kept sql_seg's table", object_identity(con, "sql_seg") == identity_1)
    finally:
        con.close()
    time.sleep(SEAL)
    runs_b = run("4b seg_totals after it", "-s", "seg_totals", expect={"seg_totals": ("C", True)})
    verify("4", {**runs_a, **runs_b}, totals_current=True)

    change("DELETE FROM sql.dbo.orders WHERE id = 12",
           "INSERT INTO sql.dbo.customers VALUES (5, 'retail')",
           "INSERT INTO sql.dbo.orders VALUES (16, 5, 'apac', 4.00)", captured=1)
    runs = run("5 changes, 4 threads", expect={"sql_seg": ("C", True), "seg_totals": ("C", None)}, threads=4)
    verify("5", runs)
    time.sleep(SEAL)
    runs = run("5b catch up", expect={"sql_seg": ("C", False), "seg_totals": ("C", None)})
    verify("5b", runs, totals_current=True)

    # a change that moves an order between regions of one segment: the first model changes, the totals do not
    change("UPDATE sql.dbo.orders SET region = 'us' WHERE id = 13")
    runs = run("6 a change the totals do not see", expect={"sql_seg": ("C", True), "seg_totals": ("C", None)})
    verify("6", runs)
    time.sleep(SEAL)
    runs = run("6b", "-s", "seg_totals", expect={"seg_totals": ("C", False)})
    verify("6b", runs, totals_current=True)

    # the first model's target dropped outside dbt (DROP TABLE of a system-versioned table removes its history too):
    # dbt creates it again, and the second model must notice that sql_seg is a new table and start from nothing
    change("DROP TABLE sql.dbo.sql_seg", "INSERT INTO sql.dbo.orders VALUES (17, 2, 'us', 1.25)")
    con = connect()
    try:
        left = scalar(con, "SELECT n FROM fabricator_query('sql', 'SELECT count(*) AS n FROM sys.tables "
                           "WHERE name IN (''sql_seg'', ''sql_seg_history'')')")
        check("7: the DROP removed sql_seg and its history", left == 0, left)
    finally:
        con.close()
    runs = run("7 sql_seg dropped and created again", expect={"sql_seg": ("R", True), "seg_totals": ("R", None)})
    verify("7", runs)
    reason = runs.get("seg_totals", {}).get("cursor", {}).get("reset") or ""
    print(f"  (seg_totals: {reason})")
    check("7: seg_totals says why it started from nothing", "sql_seg" in reason and "created again" in reason, reason)
    time.sleep(SEAL)
    runs = run("7b after that", expect={"sql_seg": ("C", False), "seg_totals": ("C", None)})
    verify("7b", runs, totals_current=True)

    # two runs of sql_seg at once, after a change of each source kind: one commits, the other is refused and leaves
    # nothing on the server; the next run goes on from the winner
    change("UPDATE sql.dbo.orders SET amount = amount + 1 WHERE id = 14")
    runs = race("8a two runs at once (temporal change)", "sql_seg")
    verify("8a", runs)
    change("UPDATE sql.dbo.customers SET segment = 'gov' WHERE cust = 5", captured=2)
    runs = race("8b two runs at once (CDC change)", "sql_seg")
    verify("8b", runs)
    runs = run("8c after them", expect={"sql_seg": ("C", False), "seg_totals": ("C", None)})
    verify("8c", runs)
    time.sleep(SEAL)

    runs = run("9 no change", expect={"sql_seg": ("C", False), "seg_totals": ("C", False)})
    verify("9", runs, totals_current=True)

    # names as DuckDB reads them (§11.11): a temporal source whose columns are mixed case and one has a space, reached
    # in other spellings, quoted and not; a SQL Server target spelled as DuckDB spells the view's columns, its primary
    # key named in another case. The string literal with double quotes stays as written
    change("CREATE TABLE sql.dbo.\"Kunden\" (\"KundenId\" INTEGER PRIMARY KEY, \"Kunden Name\" VARCHAR, "
           "\"UMSATZ\" DECIMAL(18,2), \"Region\" VARCHAR) WITH (system_versioning = true, varchar_length = 50)",
           "INSERT INTO sql.dbo.kunden VALUES (1, 'Ann', 5.50, 'eu'), (2, 'Bob', 7.25, 'say \"EU\"'), "
           "(3, 'Ann', 1.00, 'us'), (4, 'Cleo', 2.00, 'eu')")
    sel = ["-s", "case_names"]
    on = {"case_names": True}
    runs = run("10 mixed-case names, first run", *sel, vars_=on, expect={"case_names": ("R", True)})
    verify_cases("10", runs, columns=True)
    change("INSERT INTO sql.dbo.kunden VALUES (5, 'Bob', 3.00, 'eu')",
           "UPDATE sql.dbo.KUNDEN SET umsatz = 10.00 WHERE kundenid = 1")
    runs = run("11 mixed-case names, a change", *sel, vars_=on, expect={"case_names": ("C", True)})
    verify_cases("11", runs)
    runs = run("12 mixed-case names, no change", *sel, vars_=on, expect={"case_names": ("C", False)})
    verify_cases("12", runs)

    print()
    keep = os.environ.get("IVM_DBT_KEEP") == "1"
    if not keep:
        drop_database()
    if FAILURES:
        print(f"FAILED: {len(FAILURES)} check(s): " + "; ".join(FAILURES))
        print(f"(work dir kept: {WORK})")
        return 1
    print("ALL CHECKS PASSED")
    if not keep:
        shutil.rmtree(WORK, ignore_errors=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
