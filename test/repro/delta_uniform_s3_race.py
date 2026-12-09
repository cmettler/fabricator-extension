"""Race for UniForm for Iceberg on the Delta provider over s3 (docs/iceberg-provider.md §0l, §0m): W writer PROCESSES x C
commits into one partitioned table with "delta.universalFormat.enabledFormats" = 'iceberg', all at once. Each commit is
converted to Iceberg by engineered-wood's converter right after it; a conversion that loses the race to another one
leaves the commits it missed to the next conversion, which replays them (EW #1129). At the end the Iceberg view
(DuckDB's iceberg_scan on the table folder) must equal the Delta view, both ways, and on V3 every row's _row_id must
equal its __delta_row_id.

mode 'insert': every commit is a one-row INSERT. mode 'mixed': every 4th commit of a writer instead DELETEs the
writer's own row from three commits earlier (a deletion vector on V3, copy-on-write on V2), so deletes race appends.
A copy-on-write DELETE that loses to a concurrent commit fails LOUDLY ("concurrent modification ... Retry the
statement") and keeps its row; the run counts those and checks that nothing is lost SILENTLY. 'plain' is the control
without UniForm (copy-on-write, no IcebergCompat): it shows those refusals are Delta's, not the converter's.

Needs the docker compose stack (RustFS on FABRICATOR_S3_ENDPOINT, default localhost:9000), the loadable built for the
same DuckDB as the python wheel, its managed payload in FABRICATOR_MANAGED_DIR, the wheel's httpfs / avro / iceberg
extensions installed, and verify_delta_catalog_s3.test (its s3 secret is used, never printed).
usage: python -I test/repro/delta_uniform_s3_race.py <loadable> test/verify_delta_catalog_s3.test
       s3://fabricator/<prefix> v2|v3|plain insert|mixed [writers] [commits]"""
import multiprocessing as mp
import os
import re
import sys
import time


def secret_statement(suite):
    text = open(suite, encoding='utf-8').read()
    found = re.findall(r"statement ok\n(CREATE SECRET minio_s3 .*?);\n", text, re.S)
    assert len(found) == 1
    return found[0].replace('${FABRICATOR_S3_ENDPOINT}', os.environ.get('FABRICATOR_S3_ENDPOINT', 'localhost:9000'))


def connect(loadable, suite, root, alias='lake', extra=''):
    import duckdb
    con = duckdb.connect(config={"allow_unsigned_extensions": "true"})
    con.execute(f"LOAD '{loadable}'")
    con.execute("LOAD httpfs")
    con.execute("SET GLOBAL enable_curl_server_cert_verification = false")
    con.execute(secret_statement(suite))
    con.execute(f"ATTACH '{root}' AS {alias} (TYPE fabricator, PROVIDER 'delta', READ_ONLY false, "
                f"SECRET minio_s3{extra})")
    return con


def writer(args):
    loadable, suite, root, mode, w, commits, barrier = args
    con = connect(loadable, suite, root)
    barrier.wait()
    errors = []
    for c in range(commits):
        try:
            if mode == 'mixed' and c % 4 == 3:
                con.execute(f"DELETE FROM lake.main.t WHERE w = {w} AND c = {c - 3}")
            else:
                con.execute(f"INSERT INTO lake.main.t VALUES ({w}, {c}, 'p{w % 3}')")
        except Exception as e:
            errors.append(str(e).splitlines()[0][:200])
    return w, errors


def main():
    loadable, suite, root, compat, mode = sys.argv[1:6]
    writers = int(sys.argv[6]) if len(sys.argv) > 6 else 6
    commits = int(sys.argv[7]) if len(sys.argv) > 7 else 8
    # 'plain' is the CONTROL: no UniForm, no IcebergCompat, deletion vectors off (copy-on-write, like V2)
    uniform = "deletion_vectors = false" if compat == 'plain' else \
        ("iceberg_compat = 'v2', deletion_vectors = false" if compat == 'v2' else "iceberg_compat = 'v3'") \
        + ", \"delta.universalFormat.enabledFormats\" = 'iceberg'"
    con = connect(loadable, suite, root)
    con.execute("DROP TABLE IF EXISTS lake.main.t")
    con.execute(f"CREATE TABLE lake.main.t (w INTEGER, c INTEGER, p VARCHAR) PARTITIONED BY (p) WITH ({uniform})")
    con.close()
    barrier = mp.Manager().Barrier(writers)
    t0 = time.time()
    with mp.Pool(writers) as pool:
        results = pool.map(writer, [(loadable, suite, root, mode, w, commits, barrier) for w in range(writers)])
    took = time.time() - t0
    errors = [e for _, es in results for e in es]
    deletes = (commits // 4) * writers if mode == 'mixed' else 0
    expected = writers * commits - 2 * deletes
    # A DELETE that loses to a concurrent commit fails LOUDLY on copy-on-write ("concurrent modification ... Retry the
    # statement", DeltaReader.ConcurrentModification) and leaves its row: count those, so what is checked is that
    # nothing is lost SILENTLY.
    refused = sum(1 for e in errors if 'concurrent modification during DELETE' in e)
    other = [e for e in errors if 'concurrent modification during DELETE' not in e]
    expected += refused
    # a FRESH connection: no catalog entry cached from before the writers ran
    con = connect(loadable, suite, root)
    p = root.rstrip('/') + '/t'
    delta_rows = con.execute("SELECT count(*) FROM lake.main.t").fetchone()[0]
    commits_delta = con.execute(f"SELECT count(*) FROM glob('{p}/_delta_log/*.json')").fetchone()[0]
    if compat == 'plain':
        ok = not other and delta_rows == expected
        print(f"{compat} {mode} {writers}x{commits}: {took:.0f}s, deletes refused {refused}, other errors {len(other)}, "
              f"rows delta {delta_rows} expected {expected}, delta commits {commits_delta} -> {'OK' if ok else 'BROKEN'}")
        return
    con.execute("LOAD avro")
    con.execute("LOAD iceberg")
    ice_rows = con.execute(f"SELECT count(*) FROM iceberg_scan('{p}')").fetchone()[0]
    a, b = con.execute(
        f"SELECT (SELECT count(*) FROM (SELECT * FROM lake.main.t EXCEPT ALL SELECT * FROM iceberg_scan('{p}'))), "
        f"(SELECT count(*) FROM (SELECT * FROM iceberg_scan('{p}') EXCEPT ALL SELECT * FROM lake.main.t))").fetchone()
    snaps = con.execute(f"SELECT count(*) FROM iceberg_snapshots('{p}')").fetchone()[0]
    versions = con.execute(f"SELECT count(*) FROM glob('{p}/metadata/v*.metadata.json')").fetchone()[0]
    lineage = ''
    if compat == 'v3':
        eq = con.execute(
            f"SELECT count(*) FILTER (WHERE d.__delta_row_id = i._row_id) FROM "
            f"(SELECT w, c, __delta_row_id FROM lake.main.t) d JOIN (SELECT w, c, _row_id FROM iceberg_scan('{p}')) i "
            f"USING (w, c)").fetchone()[0]
        lineage = f" row ids equal {eq}/{delta_rows}"
    # one Iceberg snapshot per Delta commit after the CREATE (every commit here changes data)
    ok = not other and delta_rows == expected and ice_rows == expected and a == 0 and b == 0 \
        and snaps == commits_delta - 1 \
        and (compat != 'v3' or lineage.endswith(f"{delta_rows}/{delta_rows}"))
    print(f"{compat} {mode} {writers}x{commits}: {took:.0f}s, deletes refused {refused}, other errors {len(other)}, "
          f"rows delta {delta_rows} iceberg {ice_rows} expected {expected}, except-all {a}/{b}, delta commits "
          f"{commits_delta}, iceberg metadata versions {versions}, snapshots {snaps}{lineage} -> {'OK' if ok else 'BROKEN'}")
    for e in sorted(set(errors))[:5]:
        print("  error:", e)


if __name__ == '__main__':
    main()
