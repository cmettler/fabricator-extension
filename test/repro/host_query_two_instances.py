"""Two DuckDB instances in one process, both loading fabricator (docs/known-limitations.md 1.43, ABI v105).
A host query made for instance A must run on A: a Delta INSERT and a read with fabricator_file_scan = false (both host
queries), after a second instance B loaded fabricator and after B closed. With FABRICATOR_PLUGIN_DIR pointing at the
sample plugin, also plug_host_exec on a table that exists only in A (a neutral and an inherited session). Before v105:
the plugin query failed with "Table ... does not exist" while B was open (it ran on B), and after B closed every host
query of A failed with "host database not available". The gate is the distribution smoke's check [1b].
Env: FABRICATOR_EXTENSION (the loadable), FABRICATOR_MANAGED_DIR, a duckdb python wheel of the loadable's version.
"""
import os, sys, tempfile, duckdb
EXT = os.environ["FABRICATOR_EXTENSION"]
W = tempfile.mkdtemp(prefix="hq2_").replace("\\", "/")

def open_(name):
    c = duckdb.connect(f"{W}/{name}.duckdb", config={"allow_unsigned_extensions": "true"})
    c.execute(f"LOAD '{EXT}'")
    return c

def show(label, f):
    try:
        print(label, "->", f())
    except Exception as e:
        print(label, "-> ERROR", str(e).splitlines()[0][:220])

a = open_("a")
a.execute(f"ATTACH '{W}/lakeA' AS lake (TYPE fabricator, PROVIDER 'delta')")
a.execute("CREATE TABLE lake.main.t AS SELECT i FROM range(5) r(i)")
a.execute("CREATE TABLE only_in_a AS SELECT 42 AS x")
show("A alone: delta read", lambda: a.execute("SELECT count(*), sum(i) FROM lake.main.t").fetchone())
b = open_("b")
b.execute(f"ATTACH '{W}/lakeB' AS lake (TYPE fabricator, PROVIDER 'delta')")
b.execute("CREATE TABLE lake.main.t AS SELECT i FROM range(100) r(i)")
show("A after B loaded: delta read", lambda: a.execute("SELECT count(*), sum(i) FROM lake.main.t").fetchone())
show("A after B loaded: delta.snapshots", lambda: a.execute("SELECT count(*) FROM lake.delta.snapshots('main.t')").fetchone())
def checks(when):
    show(f"A {when}: delta INSERT", lambda: a.execute("INSERT INTO lake.main.t SELECT 1000 + i FROM range(3) r(i)").fetchone())
    show(f"A {when}: delta read after it", lambda: a.execute("SELECT count(*), sum(i) FROM lake.main.t").fetchone())
    a.execute("SET fabricator_file_scan = false")
    show(f"A {when}: delta read, file scan off", lambda: a.execute("SELECT count(*), sum(i) FROM lake.main.t").fetchone())
    a.execute("RESET fabricator_file_scan")
    show(f"A {when}: fabricator_host_query on a table of A only", lambda: a.execute("SELECT * FROM fabricator_host_query('SELECT x FROM only_in_a')").fetchall())
    if os.environ.get("FABRICATOR_PLUGIN_DIR"):
        show(f"A {when}: plugin host query (neutral) on a table of A only", lambda: a.execute("SELECT plug_host_exec('SELECT x::BIGINT FROM only_in_a', false)").fetchone())
        show(f"A {when}: plugin host query (inherit) on a table of A only", lambda: a.execute("SELECT plug_host_exec('SELECT x::BIGINT FROM only_in_a', true)").fetchone())
checks("after B loaded")
b.close()
show("A after B closed: delta read", lambda: a.execute("SELECT count(*), sum(i) FROM lake.main.t").fetchone())
checks("after B closed")
a.close()
