#!/usr/bin/env python3
"""IVM over two CDC tables while writers commit (docs/ivm/09 §11.12, 'concurrent writers during a CDC run').
A writer moves amounts between table a and table b, each move ONE transaction (two updates), plus deletes that move a
balance away and inserts of empty accounts: the total over both tables never changes. The view keeps the total per
table; after every run the target's sum must be the invariant (a consistent cut), and after the writer stops and the
capture caught up, a last run must make the target equal the view of the live tables. Database IvmCdcRace (dropped
at the end unless RACE_KEEP=1). Env: FABRICATOR_EXTENSION, FABRICATOR_MANAGED_DIR (a payload published with
-IncludeIvm), MSSQL_TESTDB_DSN, FABRICATOR_IVM=1; RACE_RUNS (15), RACE_GAP (0.3 s), RACE_WRITERS (2), RACE_SEPARATE=1
(each writer in a DuckDB instance of its own: shows fabricator's process-wide host database, §11.12).
Exit 0 = every run held the invariant and the last run equals the live tables. A reset run is brought to one position
since §11.14; one that says 'not aligned' (the capture did not pass it in time) may be off and is reported apart. A
run whose live total drifted is VOID (the writer broke the invariant, not IVM).
"""
import json
import os
import random
import re
import sys
import tempfile
import threading
import time

import duckdb

EXT = os.environ["FABRICATOR_EXTENSION"]
ADMIN_DSN = os.environ["MSSQL_TESTDB_DSN"]
DB = "IvmCdcRace"
DSN = re.sub(r"(?i)(Database|Initial Catalog)=[^;]*", "Database=" + DB, ADMIN_DSN)
WORK = tempfile.mkdtemp(prefix="ivm_cdc_race_").replace("\\", "/")
ACCOUNTS = 40
TOTAL = ACCOUNTS * 2 * 1000
RUNS = int(os.environ.get("RACE_RUNS", "15"))
GAP = float(os.environ.get("RACE_GAP", "0.3"))


def mask(text):
    return re.sub(r"(?i)(password|pwd)=[^;'\"]*", r"\1=***", str(text))


def connect(dsn=DSN, alias="sql", path=":memory:"):
    con = duckdb.connect(path, config={"allow_unsigned_extensions": "true"})
    con.execute(f"LOAD '{EXT}'")
    con.execute(f"ATTACH '{dsn}' AS {alias} (TYPE fabricator)")
    return con


def exec_(con, alias, t):
    con.execute(f"SELECT fabricator_exec('{alias}', ?)", [t])


def drop_database():
    con = connect(ADMIN_DSN, "adm")
    try:
        exists = con.execute(f"SELECT n FROM fabricator_query('adm', 'SELECT count(*) AS n FROM sys.databases "
                             f"WHERE name = ''{DB}''')").fetchone()[0]
    finally:
        con.close()
    if exists:
        con = connect()
        try:
            exec_(con, "sql", "DECLARE @t int = 0; WHILE @t < 10 BEGIN SET @t = @t + 1; BEGIN TRY IF EXISTS (SELECT 1 "
                  "FROM sys.databases WHERE database_id = DB_ID() AND is_cdc_enabled = 1) EXEC sys.sp_cdc_disable_db; "
                  "BREAK; END TRY BEGIN CATCH IF @t >= 10 THROW; WAITFOR DELAY '00:00:01'; END CATCH END")
        finally:
            con.close()
        con = connect(ADMIN_DSN, "adm")
        try:
            exec_(con, "adm", f"ALTER DATABASE {DB} SET SINGLE_USER WITH ROLLBACK IMMEDIATE")
            exec_(con, "adm", f"DROP DATABASE {DB}")
        finally:
            con.close()


def setup():
    drop_database()
    con = connect(ADMIN_DSN, "adm")
    try:
        exec_(con, "adm", f"CREATE DATABASE {DB}")
        exec_(con, "adm", f"ALTER DATABASE {DB} SET ALLOW_SNAPSHOT_ISOLATION ON")
    finally:
        con.close()
    con = connect()
    try:
        exec_(con, "sql", "EXEC sys.sp_cdc_enable_db")
        for t in ("a", "b"):
            con.execute(f"CREATE TABLE sql.dbo.{t} (id INTEGER PRIMARY KEY, bal DECIMAL(18,2))")
            con.execute(f"SELECT * FROM sql.cdc.enable('dbo.{t}')")
            con.execute(f"INSERT INTO sql.dbo.{t} SELECT i, 1000 FROM range({ACCOUNTS}) r(i)")
    finally:
        con.close()


STOP = threading.Event()
DONE = {"tx": 0, "errors": 0, "last_error": None}


def writer(seed, shared):
    rnd = random.Random(seed)
    # RACE_SEPARATE=1: a DuckDB instance of its own (fabricator loaded again); else a connection of the main one
    con = connect() if os.environ.get("RACE_SEPARATE") == "1" else shared.cursor()
    next_id = 1000 + seed * 100000
    try:
        while not STOP.is_set():
            src, dst = rnd.choice([("a", "b"), ("b", "a"), ("a", "a"), ("b", "b")])
            i, j = rnd.randrange(ACCOUNTS), rnd.randrange(ACCOUNTS)
            x = rnd.randint(1, 9)
            kind = rnd.random()
            if kind < 0.85:
                t = (f"BEGIN TRAN; UPDATE dbo.{src} SET bal = bal - {x} WHERE id = {i}; "
                     f"UPDATE dbo.{dst} SET bal = bal + {x} WHERE id = {j}; COMMIT")
            elif kind < 0.93:
                # a new account, empty, then a move into it in the same transaction
                next_id += 1
                t = (f"BEGIN TRAN; INSERT INTO dbo.{dst} VALUES ({next_id}, 0); "
                     f"UPDATE dbo.{src} SET bal = bal - {x} WHERE id = {i}; "
                     f"UPDATE dbo.{dst} SET bal = bal + {x} WHERE id = {next_id}; COMMIT")
            else:
                # an account of the new ones closed: its balance moved to account j of the other table, then deleted
                # (the balance is read under UPDLOCK, HOLDLOCK: two writers closing the same account must not both
                # credit its balance; MEASURED without it, the live total drifted)
                t = (f"BEGIN TRAN; DECLARE @k int, @v decimal(18,2); SELECT TOP 1 @k = id, @v = bal FROM dbo.{src} "
                     f"WITH (UPDLOCK, HOLDLOCK) WHERE id >= 1000 ORDER BY id; "
                     f"IF @k IS NOT NULL BEGIN DELETE FROM dbo.{src} WHERE id = @k; "
                     f"UPDATE dbo.{dst} SET bal = bal + @v WHERE id = {j}; END; COMMIT")
            try:
                exec_(con, "sql", "SET XACT_ABORT ON; " + t)
                DONE["tx"] += 1
            except duckdb.Error as e:
                DONE["errors"] += 1
                DONE["last_error"] = mask(str(e).splitlines()[0])
                exec_(con, "sql", "IF @@TRANCOUNT > 0 ROLLBACK")
    finally:
        con.close()


VIEW = ("SELECT t, SUM(bal) AS total, COUNT(*) AS n FROM "
        "(SELECT ''a'' AS t, bal FROM a UNION ALL SELECT ''b'' AS t, bal FROM b) u GROUP BY t")


def notes(c):
    return {k: v.get("note") for k, v in c.get("sources", {}).items() if v.get("note")}


def unaligned(c):
    return any("not aligned" in (v.get("note") or "") for v in c.get("sources", {}).values())


def ivm_run(con):
    con.execute("DROP TABLE IF EXISTS d")
    con.execute(f"CREATE TEMP TABLE d AS SELECT * FROM ivm_delta('{VIEW}', sources := {{'a': 'sql.dbo.a', 'b': 'sql.dbo.b'}}, "
                f"key := 't', state := '{WORK}/state', committed_run := getvariable('run'))")
    op, run, cursor = con.execute("SELECT _ivm_op, _ivm_run, _ivm_cursor FROM d WHERE _ivm_op IN ('C', 'R', 'N')").fetchone()
    con.execute("BEGIN")
    con.execute("DELETE FROM mv WHERE EXISTS (SELECT 1 FROM d WHERE _ivm_op = 'R')")
    con.execute("MERGE INTO mv m USING (SELECT * FROM d WHERE _ivm_op IN ('U', 'D')) s ON m.t = s.t "
                "WHEN MATCHED AND s._ivm_op = 'D' THEN DELETE WHEN MATCHED THEN UPDATE SET total = s.total, n = s.n "
                "WHEN NOT MATCHED AND s._ivm_op = 'U' THEN INSERT VALUES (s.t, s.total, s.n)")
    con.execute("COMMIT")
    con.execute(f"SET VARIABLE run = {run}")
    c = json.loads(cursor)
    pos = {k: (v.get("position") or "")[-8:] for k, v in c.get("sources", {}).items()}
    s, rows = con.execute("SELECT sum(total), sum(n) FROM mv").fetchone()
    return op, s, rows, pos, c


def main():
    print(f"work {WORK}")
    setup()
    con = connect(path=WORK + "/ivm.duckdb")
    # the capture job must have scanned both capture instances once (their retention floors), else cdc.changes refuses
    for _ in range(60):
        floors = con.execute("SELECT n FROM fabricator_query('sql', 'SELECT count(*) AS n FROM cdc.change_tables "
                             "WHERE sys.fn_cdc_get_min_lsn(capture_instance) IS NOT NULL')").fetchone()[0]
        if floors == 2:
            break
        time.sleep(1)
    con.execute("CREATE TABLE mv (t VARCHAR, total DECIMAL(38,2), n BIGINT)")
    con.execute("SET VARIABLE run = NULL")
    writers = [threading.Thread(target=writer, args=(k, con)) for k in range(int(os.environ.get("RACE_WRITERS", "2")))]
    for w in writers:
        w.start()
    time.sleep(2)
    bad = []
    results = []
    try:
        for r in range(RUNS):
            t0 = time.time()
            op, s, rows, pos, c = ivm_run(con)
            results.append((op, s, unaligned(c)))
            ok = s == TOTAL
            if not ok:
                bad.append(r)
            print(f"run {r:2d} {op} total {s} rows {rows} {'OK' if ok else 'OFF BY ' + str(s - TOTAL)} "
                  f"pos {pos} tx {DONE['tx']} ({time.time() - t0:.1f} s)"
                  + (f" reset: {c.get('reset')} notes: {notes(c)}" if op == 'R' else ""))
            time.sleep(GAP)
    finally:
        STOP.set()
        for w in writers:
            w.join()
    print(f"writer: {DONE['tx']} transactions, {DONE['errors']} errors {DONE['last_error'] or ''}")
    # let the capture catch up: the watermark stops moving
    last, stable = None, 0
    while stable < 4:
        m = con.execute("SELECT hex(sql.cdc.max_position())").fetchone()[0]
        stable = stable + 1 if m == last else 0
        last = m
        time.sleep(2)
    for k in range(3):
        op, s, rows, pos, c = ivm_run(con)
        print(f"final {k} {op} total {s} rows {rows} pos {pos}")
    live = ("SELECT t, SUM(bal) AS total, COUNT(*) AS n FROM (SELECT 'a' AS t, bal FROM sql.dbo.a UNION ALL "
            "SELECT 'b' AS t, bal FROM sql.dbo.b) GROUP BY t")
    extra = con.execute(f"SELECT count(*) FROM (SELECT * FROM mv EXCEPT ALL {live})").fetchone()[0]
    missing = con.execute(f"SELECT count(*) FROM ({live} EXCEPT ALL SELECT * FROM mv)").fetchone()[0]
    livesum = con.execute(f"SELECT sum(total) FROM ({live})").fetchone()[0]
    print(f"final equals the live view: {extra == 0 and missing == 0} ({extra} too many, {missing} missing); "
          f"live total {livesum}")
    print(f"runs off the invariant: {bad}; of them reset runs that were not aligned: "
          f"{[r for r in bad if results[r][0] == 'R' and results[r][2]]}")
    con.close()
    if os.environ.get("RACE_KEEP") != "1":
        drop_database()
    if livesum != TOTAL:
        print("VOID: the writer broke the invariant (live total drifted)")
    return 0 if (extra == 0 and missing == 0 and livesum == TOTAL
                 and not [r for r in bad if not (results[r][0] == 'R' and results[r][2])]) else 1


if __name__ == "__main__":
    sys.exit(main())
