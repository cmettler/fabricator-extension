"""Race for ewiceberg's FILE-SYSTEM catalog on s3 (docs/iceberg-provider.md §0i): W writer PROCESSES x C single-row
INSERTs (one commit each) into one table, all at once. Counts the rows, the metadata versions, loud failures and
(with a log dir: Debug logging per writer) the conditional PUTs that lost, i.e. the collisions the guard caught.
A file-system catalog commits version N+1 by creating vN+1.metadata.json if absent; only with the s3 secret NAMED on
the ATTACH is that one conditional PUT (S3CommitFileSystem). Measured 2026-12-05 on the iceberg rig's RustFS, 6 x 8:
named 48/48 three times (71-98 collisions caught); not named 32/48, 16 lost without an error.

Needs the iceberg rig (docker compose --profile iceberg), an -IncludeIceberg payload in FABRICATOR_MANAGED_DIR, the
loadable built for the same DuckDB as the python wheel, and verify_ewiceberg.test (its s3 secret is used, never
printed).
usage: python -I test/repro/ewiceberg_fs_race.py <loadable> test/verify_ewiceberg.test s3://warehouse/<prefix>
       named|unnamed [writers] [commits] [logdir]"""
import multiprocessing as mp
import os
import re
import sys
import time


def setup_statements(suite):
    text = open(suite, encoding='utf-8').read()
    out = []
    for stmt in re.findall(r"statement ok\n(.*?);\n", text, re.S):
        if stmt.startswith('CREATE SECRET'):
            out.append(stmt)
    assert len(out) == 1
    return out


def secret_name(stmt):
    return re.match(r"CREATE SECRET (\w+)", stmt).group(1)


def connect(loadable, suite, root, mode, log=None):
    if log:
        os.environ['FABRICATOR_LOG_LEVEL'] = 'Debug'
        os.environ['FABRICATOR_LOG_FILE'] = log
    import duckdb
    con = duckdb.connect(config={"allow_unsigned_extensions": "true"})
    con.execute(f"LOAD '{loadable}'")
    con.execute("LOAD httpfs")
    stmts = setup_statements(suite)
    for s in stmts:
        con.execute(s)
    named = f", SECRET {secret_name(stmts[0])}" if mode == 'named' else ''
    con.execute(f"ATTACH '{root}' AS fs (TYPE fabricator, PROVIDER 'ewiceberg'{named})")
    return con


def writer(args):
    loadable, suite, root, mode, w, commits, barrier, logdir = args
    log = os.path.join(logdir, f'race_w{w}.log') if logdir else None
    con = connect(loadable, suite, root, mode, log)
    barrier.wait()
    errors = []
    for c in range(commits):
        try:
            con.execute(f"INSERT INTO fs.ns.t VALUES ({w}, {c})")
        except Exception as e:
            errors.append(str(e).splitlines()[0][:200])
    return w, errors


def main():
    loadable, suite, root, mode = sys.argv[1:5]
    writers = int(sys.argv[5]) if len(sys.argv) > 5 else 6
    commits = int(sys.argv[6]) if len(sys.argv) > 6 else 8
    logdir = sys.argv[7] if len(sys.argv) > 7 else None
    con = connect(loadable, suite, root, mode)
    con.execute("CREATE SCHEMA IF NOT EXISTS fs.ns")
    con.execute("DROP TABLE IF EXISTS fs.ns.t")
    # plenty of retries, so that a writer running out of them is not what the run measures
    con.execute("CREATE TABLE fs.ns.t (w INTEGER, c INTEGER) WITH (\"commit.retry.num-retries\" = '100', "
                "\"commit.retry.min-wait-ms\" = '10', \"commit.retry.max-wait-ms\" = '200', "
                "\"commit.retry.total-timeout-ms\" = '600000')")
    con.close()
    if logdir:
        for f in os.listdir(logdir):
            if f.startswith('race_w'):
                os.remove(os.path.join(logdir, f))
    ctx = mp.get_context('spawn')
    with ctx.Manager() as m:
        barrier = m.Barrier(writers)
        t0 = time.time()
        with ctx.Pool(writers) as pool:
            results = pool.map(writer, [(loadable, suite, root, mode, w, commits, barrier, logdir)
                                        for w in range(writers)])
        secs = time.time() - t0
    loud = sum(len(e) for _, e in results)
    con = connect(loadable, suite, root, mode)
    rows = con.execute("SELECT count(*), count(DISTINCT (w, c)) FROM fs.ns.t").fetchone()
    versions = con.execute(f"SELECT count(*) FROM glob('{root}/ns/t/metadata/v*.metadata.json')").fetchone()[0]
    lost_puts = 0
    if logdir:
        for f in os.listdir(logdir):
            if f.startswith('race_w'):
                lost_puts += open(os.path.join(logdir, f), encoding='utf-8', errors='replace').read().count(
                    'LOST (precondition failed)')
    attempted = writers * commits
    print(f"mode={mode} writers={writers} commits={commits} attempted={attempted} secs={secs:.0f}")
    print(f"  loud failures={loud} rows={rows[0]} distinct={rows[1]} metadata versions={versions} "
          f"(expected {1 + attempted - loud}) put-if-absent lost={lost_puts if logdir else 'n/a'}")
    print(f"  SILENTLY LOST commits={attempted - loud - rows[1]}")
    for w, e in results:
        if e:
            print(f"  writer {w}: {len(e)} error(s), first: {e[0]}")


if __name__ == '__main__':
    main()
