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
import time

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
    for m in re.finditer(r"ivm (\S+)\.main\.(\w+): ([CRN]) run (\d+) base (\S+) changed (\d+) cursor (\{.*\})", out):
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


def delta_version(table):
    con = connect()
    try:
        return con.execute(f"SELECT max(version) FROM lake.delta.snapshots('{table}')").fetchone()[0]
    finally:
        con.close()


def column_types(column):
    """The type of `column` in seg_region's and seg_totals' targets."""
    con = connect()
    try:
        return [con.execute(f"SELECT column_type FROM (DESCRIBE {t}) WHERE column_name = '{column}'").fetchone()[0]
                for t in ("lake.main.seg_region", "ivm.main.seg_totals")]
    finally:
        con.close()


def verify(label, runs, totals_v2=False, models=("seg_region", "seg_totals")):
    try:
        verify_(label, runs, totals_v2, models)
    except duckdb.Error as e:
        check(f"{label}: targets readable", False, str(e).splitlines()[0])


def verify_(label, runs, totals_v2, models):
    con = connect()
    try:
        truth_a = ("SELECT cu.segment, o.region, COUNT(*) AS n, SUM(o.amount) AS total "
                   "FROM lake.main.orders o JOIN lake.main.customers cu ON o.cust = cu.cust GROUP BY ALL")
        truth_b = (f"SELECT segment, SUM(n) AS n, SUM(total) AS total{', COUNT(*) AS regions' if totals_v2 else ''} "
                   f"FROM ({truth_a}) GROUP BY segment")
        for name, target, truth in (("seg_region", "lake.main.seg_region", truth_a),
                                    ("seg_totals", "ivm.main.seg_totals", truth_b)):
            if name not in models:
                continue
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


def verify_cases(label, runs, targets, columns=False):
    """Steps 18-20: each target equals the view recomputed by DuckDB (the same names in DuckDB's spellings), its
    marker holds its run, and (columns=True) its columns are spelled as DuckDB spells the view's."""
    truth = ("SELECT \"Kunden Name\", SUM(\"UMSATZ\") AS \"Total\", COUNT(*) AS N, MAX(\"KundenId\") AS Last_Id "
             "FROM lake.main.\"Kunden\" WHERE \"Region\" <> 'say \"EU\"' GROUP BY ALL")
    con = connect()
    try:
        for model, target in targets.items():
            extra = con.execute(f"SELECT count(*) FROM (SELECT * FROM {target} EXCEPT ALL {truth})").fetchone()[0]
            missing = con.execute(f"SELECT count(*) FROM ({truth} EXCEPT ALL SELECT * FROM {target})").fetchone()[0]
            check(f"{label}: {model} equals its view", extra == 0 and missing == 0,
                  f"{extra} rows too many, {missing} missing")
            if columns:
                names = [r[0] for r in con.execute(f"DESCRIBE {target}").fetchall()]
                check(f"{label}: {model}'s columns spelled as DuckDB spells them",
                      names == ["Kunden Name", "Total", "N", "Last_Id"], f"{names}")
            if model in runs:
                if target.startswith("lake."):
                    v = con.execute(f"SELECT version FROM lake.delta.get_transaction_version('main.{model}', "
                                    "'fabricator.ivm')").fetchone()[0]
                else:
                    v = con.execute(f"SELECT run FROM ivm.main.ivm_state WHERE target = '{target}'").fetchone()[0]
                check(f"{label}: {model}'s marker holds its run", v == runs[model]["run"], f"{v}")
        check(f"{label}: the view's rows", con.execute(f"SELECT count(*) FROM ({truth})").fetchone()[0] >= 2)
    finally:
        con.close()


# Why a loser of a two-runs-at-once round may fail: the compare-and-set of the Delta marker (the app transaction's
# expected version) found another run there, or Delta's own check found the table moved under a change that does not
# commute with this one.
LOSER_REASONS = (r"transaction version conflict on '[^']*' for app 'fabricator\.ivm'", r"delta transaction conflict on")


def race(label, model, barrier_ms=8000, reasons=LOSER_REASONS):
    """Two dbt processes run `model` at once: their own DuckDB files, the Delta target (its marker) and the state
    directory shared. The model's test hook (IVM_DBT_BARRIER_MS) holds each run after ivm_delta and before its
    transaction, so both compute from the same committed run, and exactly one of them may commit."""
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
    computed = [re.search(rf"ivm \S+\.main\.{model}: computed ([CRN]) run (\d+) base (\S+)", o) for o in outs]
    print(f"  (exits {rcs}, {secs[0]:.1f} s and {secs[1]:.1f} s; computed from base "
          f"{[c.group(3) if c else None for c in computed]})")
    check(f"{label}: both runs computed their change", all(computed))
    check(f"{label}: both computed from the same committed run",
          all(computed) and computed[0].group(3) == computed[1].group(3))
    check(f"{label}: exactly one run committed", sorted(rc == 0 for rc in rcs) == [False, True], f"exits {rcs}")
    if sorted(rc == 0 for rc in rcs) != [False, True]:
        for o in outs:
            print(o[-3000:])
        return {}
    winner, loser = (0, 1) if rcs[0] == 0 else (1, 0)
    reason = next((m.group(0) for r in reasons for m in [re.search(r, outs[loser])] if m), None)
    print(f"  (the loser: {reason or outs[loser][-1500:]})")
    check(f"{label}: the loser failed for a reason of the protocol", reason is not None)
    runs = {}
    for m in re.finditer(r"ivm (\S+)\.main\.(\w+): ([CRN]) run (\d+) base (\S+) changed (\d+) cursor (\{.*\})",
                         outs[winner]):
        runs[m.group(2)] = {"op": m.group(3), "run": int(m.group(4)), "changed": int(m.group(6)),
                            "cursor": json.loads(m.group(7))}
    check(f"{label}: the winner committed its computed run",
          model in runs and computed[winner] is not None and runs[model]["run"] == int(computed[winner].group(2)))
    return runs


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

    # no source moved: 'N', and nothing is written (no empty Delta version on the target)
    before = delta_version("main.seg_region")
    runs = run("3 no change", expect={"seg_region": ("N", False), "seg_totals": ("N", False)})
    verify("3", runs)
    check("3: no new version on seg_region's Delta target", delta_version("main.seg_region") == before,
          f"{before} -> {delta_version('main.seg_region')}")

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

    runs = run("11 after that", expect={"seg_region": ("N", False), "seg_totals": ("N", False)})
    verify("11", runs)

    # two runs of seg_region at once, after a change: one commits, the other is refused at COMMIT and leaves no
    # version on the target; the next run goes on from the winner
    change("UPDATE lake.main.orders SET amount = amount + 1 WHERE id = 14")
    runs = race("12a two runs at once (an update)", "seg_region")
    verify("12a", runs, models=("seg_region",))
    change("INSERT INTO lake.main.orders VALUES (18, 3, 'apac', 2.75)", "DELETE FROM lake.main.orders WHERE id = 16")
    runs = race("12b two runs at once (an insert and a delete)", "seg_region")
    verify("12b", runs, models=("seg_region",))
    # a commit that changes no value of the view: the cursor moves, both compute 'C' with no rows, neither commit
    # touches a data file, so Delta's own check lets both through, and the compare-and-set of the marker
    # (expected := the base run) is what refuses the second. (Without any source commit both would take 'N' and
    # write nothing.)
    change("UPDATE lake.main.orders SET amount = amount")
    runs = race("12c two runs at once (no change to the view)", "seg_region", reasons=LOSER_REASONS[:1])
    verify("12c", runs, models=("seg_region",))
    runs = run("12d after them", expect={"seg_region": ("N", False), "seg_totals": ("C", True)})
    verify("12d", runs)
    runs = run("13 no change", expect={"seg_region": ("N", False), "seg_totals": ("N", False)})
    verify("13", runs)

    # the same column names with another type: both targets are created again (the Delta one keeps its log) and both
    # views start from nothing; a run after that recreates nothing (the types now read back as the view's)
    dbl = {"region_total_double": True}
    runs = run("14 total as DOUBLE", expect={"seg_region": ("R", True), "seg_totals": ("R", True)}, vars_=dbl)
    verify("14", runs)
    check("14: the targets' total columns are DOUBLE", column_types("total") == ["DOUBLE", "DOUBLE"],
          f"{column_types('total')}")
    runs = run("15 no change, still DOUBLE", expect={"seg_region": ("N", False), "seg_totals": ("N", False)}, vars_=dbl)
    verify("15", runs)
    runs = run("16 total as DECIMAL again", expect={"seg_region": ("R", True), "seg_totals": ("R", True)})
    verify("16", runs)
    check("16: the targets' total columns are DECIMAL(18,2) again", column_types("total") == ["DECIMAL(18,2)", "DECIMAL(18,2)"],
          f"{column_types('total')}")
    change("INSERT INTO lake.main.orders VALUES (19, 1, 'eu', 0.50)")
    runs = run("17 a change after that", expect={"seg_region": ("C", True), "seg_totals": ("C", True)})
    verify("17", runs)

    # names as DuckDB reads them (§11.11): a source whose columns are mixed case and one has a space, reached in other
    # spellings, quoted and not; a DuckDB and a Delta target, both spelled as DuckDB spells the view's columns. The
    # string literal with double quotes stays as written (folded, the row 'say "EU"' would get through)
    change("CREATE TABLE lake.main.\"Kunden\" AS SELECT * FROM (VALUES (1, 'Ann', 5.50::DECIMAL(18,2), 'eu'), "
           "(2, 'Bob', 7.25::DECIMAL(18,2), 'say \"EU\"'), (3, 'Ann', 1.00::DECIMAL(18,2), 'us'), "
           "(4, 'Cleo', 2.00::DECIMAL(18,2), 'eu')) v(\"KundenId\", \"Kunden Name\", \"UMSATZ\", \"Region\")")
    cases = {"case_names": "ivm.main.case_names", "case_names_lake": "lake.main.case_names_lake"}
    sel = ["-s", "case_names", "case_names_lake"]
    on = {"case_names": True}
    runs = run("18 mixed-case names, first run", *sel, vars_=on,
               expect={"case_names": ("R", True), "case_names_lake": ("R", True)})
    verify_cases("18", runs, cases, columns=True)
    change("INSERT INTO lake.main.kunden VALUES (5, 'Bob', 3.00, 'eu')",
           "UPDATE lake.main.KUNDEN SET umsatz = 10.00 WHERE kundenid = 1")
    runs = run("19 mixed-case names, a change", *sel, vars_=on,
               expect={"case_names": ("C", True), "case_names_lake": ("C", True)})
    verify_cases("19", runs, cases)
    runs = run("20 mixed-case names, no change", *sel, vars_=on,
               expect={"case_names": ("N", False), "case_names_lake": ("N", False)})
    verify_cases("20", runs, cases)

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
