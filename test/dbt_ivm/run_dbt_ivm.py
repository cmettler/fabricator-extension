#!/usr/bin/env python3
"""Drives the dbt test project of the `ivm` materialization (docs/ivm/09-table-function.md §11).

A chain of two ivm models over two Delta source tables with change data feed: `seg_region` (orders joined to
customers, grouped by segment and region; a Delta target with change data feed) and `seg_totals` (grouped by segment,
over seg_region's changes; a DuckDB target). After every dbt run both targets must equal their views recomputed by
DuckDB over the current sources, both ways, the markers must hold the runs the materialization reported, and each
model must have taken the expected path ('R' = replace, 'C' = incremental).

Needs: dbt-duckdb with duckdb 2.0.1 in the running interpreter's environment, FABRICATOR_EXTENSION (the loadable) and
FABRICATOR_MANAGED_DIR (a payload published with `publish-managed.ps1 -IncludeIvm`). IVM_DBT_S3=1 keeps seg_totals'
state on the docker rig's S3 (FABRICATOR_S3_ENDPOINT, default localhost:9000).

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

import duckdb

HERE = pathlib.Path(__file__).resolve().parent
EXT = os.environ["FABRICATOR_EXTENSION"]
WORK = pathlib.Path(tempfile.mkdtemp(prefix="dbt_ivm_")).as_posix()
S3 = os.environ.get("IVM_DBT_S3") == "1"

ENV = dict(os.environ, IVM_DBT_WORK=WORK, FABRICATOR_IVM="1", DBT_LOG_PATH=WORK + "/logs",
           DBT_TARGET_PATH=WORK + "/target")
if S3:
    # a fixed root: what an earlier execution left is older than this one's runs and is deleted by them
    ENV["IVM_DBT_STATE_TOTALS"] = "s3://fabricator/ivmstate_fixed/dbt_seg_totals"
    ENV.setdefault("IVM_S3_KEY_ID", "miniouser")
    ENV.setdefault("IVM_S3_SECRET", "miniosecret123")
    ENV.setdefault("FABRICATOR_S3_ENDPOINT", "localhost:9000")
else:
    ENV["IVM_DBT_STATE_TOTALS"] = WORK + "/state/seg_totals"

DBT = shutil.which("dbt", path=str(pathlib.Path(sys.executable).parent)) or shutil.which("dbt")
FAILURES = []


def check(label, ok, detail=""):
    print(("  ok   " if ok else "  FAIL ") + label + (f": {detail}" if detail and not ok else ""))
    if not ok:
        FAILURES.append(label)


def connect():
    con = duckdb.connect(WORK + "/ivm.duckdb", config={"allow_unsigned_extensions": "true"})
    con.execute(f"LOAD '{EXT}'")
    con.execute(f"ATTACH '{WORK}/lake' AS lake (TYPE fabricator, PROVIDER 'delta', change_data_feed true)")
    return con


def dbt(*args, threads=1):
    cmd = [DBT, "--no-use-colors", *args, "--project-dir", str(HERE), "--profiles-dir", str(HERE)]
    env = dict(ENV, IVM_DBT_THREADS=str(threads))
    p = subprocess.run(cmd, env=env, capture_output=True, text=True, encoding="utf-8", errors="replace")
    return p.returncode, p.stdout + p.stderr


def run(label, *args, expect, threads=1, vars_=None):
    """One dbt run; `expect` maps model name -> (op, changed>0 or None)."""
    print(f"--- {label}: dbt run {' '.join(args)}")
    extra = ["--vars", json.dumps(vars_)] if vars_ else []
    rc, out = dbt("run", *args, *extra, threads=threads)
    if rc != 0:
        print(out[-4000:])
    check(f"{label}: dbt exit 0", rc == 0, f"exit {rc}")
    runs = {}
    for m in re.finditer(r"ivm (\S+)\.main\.(\w+): ([CR]) run (\d+) base (\S+) changed (\d+) cursor (\{.*\})", out):
        runs[m.group(2)] = {"op": m.group(3), "run": int(m.group(4)),
                            "base": None if m.group(5) == "None" else int(m.group(5)), "changed": int(m.group(6)),
                            "cursor": json.loads(m.group(7))}
    for model, (op, changed) in expect.items():
        got = runs.get(model)
        check(f"{label}: {model} took '{op}'", got is not None and got["op"] == op, f"got {got}")
        if got is not None and changed is not None:
            check(f"{label}: {model} changed rows {'> 0' if changed else '= 0'}",
                  (got["changed"] > 0) == changed, f"got {got['changed']}")
    return runs


def verify(label, runs, totals_v2=False):
    try:
        verify_(label, runs, totals_v2)
    except duckdb.Error as e:
        check(f"{label}: targets readable", False, str(e).splitlines()[0])


def verify_(label, runs, totals_v2):
    con = connect()
    try:
        truth_a = ("SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total "
                   "FROM lake.main.orders o JOIN lake.main.customers cu ON o.cust = cu.cust GROUP BY ALL")
        truth_b = (f"SELECT segment, SUM(n) AS n, SUM(total) AS total{', COUNT(*) AS regions' if totals_v2 else ''} "
                   f"FROM ({truth_a}) GROUP BY segment")
        for name, target, truth in (("seg_region", "lake.main.seg_region", truth_a),
                                    ("seg_totals", "ivm.main.seg_totals", truth_b)):
            extra = con.execute(f"SELECT count(*) FROM (SELECT * FROM {target} EXCEPT ALL {truth})").fetchone()[0]
            missing = con.execute(f"SELECT count(*) FROM ({truth} EXCEPT ALL SELECT * FROM {target})").fetchone()[0]
            check(f"{label}: {name} equals its view", extra == 0 and missing == 0,
                  f"{extra} rows too many, {missing} missing")
        if "seg_region" in runs:
            v = con.execute("SELECT version FROM lake.delta.get_transaction_version('main.seg_region', "
                            "'fabricator.ivm')").fetchone()[0]
            check(f"{label}: seg_region's Delta marker holds its run", v == runs["seg_region"]["run"], f"{v}")
        if "seg_totals" in runs:
            v = con.execute("SELECT run FROM ivm.main.ivm_state WHERE target = 'ivm.main.seg_totals'").fetchone()[0]
            check(f"{label}: seg_totals' marker row holds its run", v == runs["seg_totals"]["run"], f"{v}")
    finally:
        con.close()


def change(*statements):
    con = connect()
    try:
        for s in statements:
            con.execute(s)
    finally:
        con.close()


def main():
    print(f"work dir {WORK}, seg_totals state {ENV['IVM_DBT_STATE_TOTALS']}")
    change("CREATE TABLE lake.main.customers AS SELECT * FROM (VALUES (1, 'retail'), (2, 'corp'), (3, 'retail'), "
           "(4, 'gov')) v(cust, segment)",
           "CREATE TABLE lake.main.orders AS SELECT * FROM (VALUES (10, 1, 'eu', 5.50::DECIMAL(18,2)), "
           "(11, 2, 'us', 7.25::DECIMAL(18,2)), (12, 3, 'eu', 1.00::DECIMAL(18,2)), (13, 4, 'eu', 2.00::DECIMAL(18,2))) "
           "v(id, cust, region, amount)")
    rc, out = dbt("deps")
    check("dbt deps", rc == 0, out[-2000:])

    runs = run("1 first run", expect={"seg_region": ("R", True), "seg_totals": ("R", True)})
    verify("1", runs)

    change("INSERT INTO lake.main.orders VALUES (14, 1, 'us', 2.00)",
           "UPDATE lake.main.orders SET amount = 6.00 WHERE id = 10",
           "DELETE FROM lake.main.orders WHERE id = 11",
           "UPDATE lake.main.customers SET segment = 'corp' WHERE cust = 3")
    runs = run("2 changes", expect={"seg_region": ("C", True), "seg_totals": ("C", True)})
    verify("2", runs)
    check("2: seg_region's run is based on run 1's", runs.get("seg_region", {}).get("base") is not None)

    runs = run("3 no change", expect={"seg_region": ("C", False), "seg_totals": ("C", False)})
    verify("3", runs)

    # the first model alone from nothing: its target is replaced, and the second model reads that as changes
    change("INSERT INTO lake.main.orders VALUES (15, 4, 'us', 9.00)")
    runs_a = run("4a full refresh of seg_region", "--full-refresh", "-s", "seg_region",
                 expect={"seg_region": ("R", True)})
    runs_b = run("4b seg_totals after it", "-s", "seg_totals", expect={"seg_totals": ("C", True)})
    verify("4", {**runs_a, **runs_b})

    change("DELETE FROM lake.main.orders WHERE id = 12",
           "INSERT INTO lake.main.customers VALUES (5, 'retail')",
           "INSERT INTO lake.main.orders VALUES (16, 5, 'apac', 4.00)")
    runs = run("5 changes, 4 threads", expect={"seg_region": ("C", True), "seg_totals": ("C", True)}, threads=4)
    verify("5", runs)

    # a changed definition with a new column: the target is recreated and the view starts from nothing
    runs = run("6 seg_totals with a new column", "-s", "seg_totals", vars_={"totals_v2": True},
               expect={"seg_totals": ("R", True)})
    verify("6", runs, totals_v2=True)

    runs = run("7 full refresh of both", "--full-refresh", expect={"seg_region": ("R", True), "seg_totals": ("R", True)})
    verify("7", runs)

    change("UPDATE lake.main.orders SET region = 'us', amount = 3.50 WHERE id = 13")
    runs = run("8 changes after the full refresh", expect={"seg_region": ("C", True), "seg_totals": ("C", True)})
    verify("8", runs)

    # a change that moves a row between regions only: the first model changes, the totals do not
    change("UPDATE lake.main.orders SET region = 'eu' WHERE id = 13")
    runs = run("9 a change the totals do not see", expect={"seg_region": ("C", True), "seg_totals": ("C", False)})
    verify("9", runs)

    # the first model's target dropped outside dbt: dbt creates it again, which starts a new Delta log; the second
    # model must notice that its cursor names a version of the dropped table and start from nothing
    change("DROP TABLE lake.main.seg_region", "INSERT INTO lake.main.orders VALUES (17, 2, 'us', 1.25)")
    runs = run("10 seg_region dropped and created again", expect={"seg_region": ("R", True), "seg_totals": ("R", True)})
    verify("10", runs)
    reason = runs.get("seg_totals", {}).get("cursor", {}).get("reset") or ""
    print(f"  (seg_totals: {reason})")
    check("10: seg_totals says why it started from nothing", "seg_region" in reason
          and ("created again" in reason or "has no version" in reason), reason)

    runs = run("11 after that", expect={"seg_region": ("C", False), "seg_totals": ("C", False)})
    verify("11", runs)

    print()
    if FAILURES:
        print(f"FAILED: {len(FAILURES)} check(s): " + "; ".join(FAILURES))
        print(f"(work dir kept: {WORK})")
        return 1
    print("ALL CHECKS PASSED")
    if os.environ.get("IVM_DBT_KEEP") != "1":
        shutil.rmtree(WORK, ignore_errors=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
