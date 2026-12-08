"""UniForm for Iceberg on Fabric's OneLake: Delta tables with iceberg_compat v2 and
"delta.universalFormat.enabledFormats" = 'iceberg', written by the Delta provider into Test/LH (dbo), one partitioned and
one not. Engineered-wood's converter (enabled on abfss:// for this measurement by a switch that has since been
removed: the result, docs/iceberg-provider.md §0l, is that OneLake writes first and EW refuses) writes Iceberg metadata
into <table>/metadata/, the folder in which OneLake keeps its OWN virtual Iceberg metadata. This measures who writes
what there, what DuckDB's iceberg_scan (EW's metadata, through version-hint.text) and OneLake's Iceberg REST catalog
(through ewiceberg) read, compared with the Delta provider, before and after OneLake's sync and after one more commit.
The tables are LEFT in Test/LH (ewuni_*) for a check in the Fabric UI; --drop drops them. Secret and token never printed.
usage: (a payload built with the switch) FABRICATOR_MANAGED_DIR=<payload> python -I test/repro/delta_uniform_fabric.py
       <loadable> <dax_secret.sql> [--drop]"""
import json
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

import duckdb

loadable, sf = sys.argv[1:3]
drop = '--drop' in sys.argv
text = open(sf, encoding='utf-8').read()
f = {k: re.search(rf"{k}\s+'([^']*)'", text).group(1) for k in ('TENANT_ID', 'CLIENT_ID', 'CLIENT_SECRET')}


def token():
    form = urllib.parse.urlencode({'grant_type': 'client_credentials', 'client_id': f['CLIENT_ID'],
                                   'client_secret': f['CLIENT_SECRET'],
                                   'scope': 'https://storage.azure.com/.default'}).encode()
    return json.load(urllib.request.urlopen(urllib.request.Request(
        f"https://login.microsoftonline.com/{f['TENANT_ID']}/oauth2/v2.0/token", data=form)))['access_token']


def rest(name):
    req = urllib.request.Request(
        f'https://onelake.table.fabric.microsoft.com/iceberg/v1/Test/LH.Lakehouse/namespaces/dbo/tables/{name}',
        headers={'Authorization': 'Bearer ' + token()})
    try:
        return json.load(urllib.request.urlopen(req))
    except urllib.error.HTTPError as e:
        return e.code


con = duckdb.connect(config={"allow_unsigned_extensions": "true"})
con.execute(f"LOAD '{loadable}'")
con.execute(text)
for s in ("INSTALL avro FROM core", "LOAD avro", "INSTALL azure FROM core", "LOAD azure",
          "INSTALL iceberg FROM core", "LOAD iceberg"):
    con.execute(s)
con.execute("ATTACH 'abfss://Test@onelake.dfs.fabric.microsoft.com/LH.Lakehouse/Tables' AS lake "
            "(TYPE fabricator, PROVIDER 'delta', SECRET fabric_sp, READ_ONLY false)")
base = 'abfss://Test@onelake.dfs.fabric.microsoft.com/LH.Lakehouse/Tables/dbo'
UNI = "iceberg_compat = 'v2', deletion_vectors = false, \"delta.universalFormat.enabledFormats\" = 'iceberg'"
tables = {'ewuni_p': ' PARTITIONED BY (p)', 'ewuni_np': ''}


def listing(t):
    rows = con.execute(f"SELECT file FROM glob('{base}/{t}/metadata/*')").fetchall()
    names = sorted(r[0].rsplit('/', 1)[1] for r in rows)
    # shorten uuids so the listing stays readable
    return [re.sub(r'[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}', '<uuid>', n) for n in names]


def compare(t, label):
    out = {}
    try:
        d1 = con.execute(f"SELECT count(*) FROM (SELECT * FROM lake.dbo.{t} EXCEPT ALL "
                         f"SELECT * FROM iceberg_scan('{base}/{t}'))").fetchone()[0]
        d2 = con.execute(f"SELECT count(*) FROM (SELECT * FROM iceberg_scan('{base}/{t}') EXCEPT ALL "
                         f"SELECT * FROM lake.dbo.{t})").fetchone()[0]
        n = con.execute(f"SELECT count(*), count(*) FILTER (WHERE p = 'a') FROM iceberg_scan('{base}/{t}')").fetchone()
        pf = con.execute(f"SELECT count(*) FROM iceberg_scan('{base}/{t}') WHERE p = 'a'").fetchone()[0]
        out['iceberg_scan (EW metadata)'] = dict(except_delta_minus_ice=d1, except_ice_minus_delta=d2, rows=n[0],
                                                 p_a=pf)
    except Exception as e:
        out['iceberg_scan (EW metadata)'] = 'ERROR ' + str(e).splitlines()[0][:200]
    out['delta'] = con.execute(f"SELECT count(*), count(*) FILTER (WHERE p = 'a') FROM lake.dbo.{t}").fetchone()
    print(f'   [{label}] {t}', json.dumps(out, default=str), flush=True)


try:
    for t, part in tables.items():
        con.execute(f"DROP TABLE IF EXISTS lake.dbo.{t}")
        con.execute(f"CREATE TABLE lake.dbo.{t} (id INTEGER, p VARCHAR, s VARCHAR, amount DECIMAL(10,2)){part} "
                    f"WITH ({UNI})")
        con.execute(f"INSERT INTO lake.dbo.{t} SELECT i::INTEGER, chr((97 + i % 3)::INTEGER), 'n' || i, "
                    f"(i * 1.25)::DECIMAL(10,2) FROM range(12) r(i)")
        con.execute(f"INSERT INTO lake.dbo.{t} VALUES (100, NULL, 'null partition', 1.00)")
        con.execute(f"DELETE FROM lake.dbo.{t} WHERE id % 5 = 0")
        con.execute(f"UPDATE lake.dbo.{t} SET p = 'a' WHERE id = 7")
        print(f'== {t}{part} written', flush=True)
        print('   metadata/', listing(t), flush=True)
        compare(t, 'right after the writes')

    t0 = time.time()
    synced = {}
    while len(synced) < len(tables) and time.time() - t0 < 900:
        for t in tables:
            if t in synced:
                continue
            r = rest(t)
            if isinstance(r, dict) and r['metadata'].get('current-snapshot-id') is not None:
                synced[t] = r
                print(t, f'OneLake REST has a snapshot after {time.time() - t0:.0f}s', flush=True)
        if len(synced) < len(tables):
            time.sleep(15)
    time.sleep(30)  # let OneLake finish writing what it writes

    con.execute("ATTACH 'Test/LH.Lakehouse' AS fab (TYPE fabricator, PROVIDER 'ewiceberg', "
                "endpoint 'https://onelake.table.fabric.microsoft.com/iceberg', SECRET fabric_sp, READ_ONLY true)")

    def onelake_side(t, label):
        r = rest(t)
        if not isinstance(r, dict):
            print(f'   [{label}] REST', r)
            return
        m = r['metadata']
        loc = re.sub(r'[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}', '<guid>',
                     r.get('metadata-location', '?'))
        props = m.get('properties', {})
        print(f'   [{label}] REST metadata-location', loc, '| snapshots', len(m.get('snapshots', [])),
              '| XTABLE source', json.loads(props.get('XTABLE_METADATA', '{}')).get('sourceIdentifier')
              if 'XTABLE_METADATA' in props else None, '| delta-version prop', props.get('delta-version'), flush=True)
        try:
            log = con.execute(f"SELECT content FROM read_text('{base}/{t}/metadata/latest_conversion_log.txt')").fetchone()[0]
            print(f'   [{label}] conversion log:', ' | '.join(l.strip() for l in log.strip().splitlines()[:6])[:600])
        except Exception as e:
            print(f'   [{label}] conversion log: n/a', str(e).splitlines()[0][:120])
        try:
            con.execute("SELECT fabricator_refresh_cache('fab')")
            got = con.execute(f"SELECT p, count(*) FROM fab.dbo.{t} GROUP BY p ORDER BY p").fetchall()
            want = con.execute(f"SELECT p, count(*) FROM lake.dbo.{t} GROUP BY p ORDER BY p").fetchall()
            pa = con.execute(f"SELECT count(*) FROM fab.dbo.{t} WHERE p = 'a'").fetchone()[0]
            print(f'   [{label}] OneLake catalog via ewiceberg', got, "p='a'", pa, '| delta', want, flush=True)
        except Exception as e:
            print(f'   [{label}] OneLake catalog via ewiceberg ERROR', str(e).splitlines()[0][:200], flush=True)

    for t in tables:
        print(f'\n== {t} after OneLake sync', 'synced' if t in synced else 'NOT synced within 900 s')
        print('   metadata/', listing(t), flush=True)
        compare(t, 'after OneLake sync')
        onelake_side(t, 'after OneLake sync')

    # one more commit: EW converts again over a folder OneLake has written into
    for t in tables:
        con.execute(f"INSERT INTO lake.dbo.{t} VALUES (200, 'a', 'late', 2.00), (201, 'b', 'late', 3.00)")
    print('\n== one more INSERT each', flush=True)
    for t in tables:
        print('   metadata/', t, listing(t), flush=True)
        compare(t, 'after one more commit')
    time.sleep(90)
    for t in tables:
        print(f'\n== {t} 90 s later')
        print('   metadata/', listing(t), flush=True)
        compare(t, '90 s after the last commit')
        onelake_side(t, '90 s after the last commit')
finally:
    if drop:
        for t in tables:
            con.execute(f"DROP TABLE IF EXISTS lake.dbo.{t}")
        print('dropped', list(tables))
    else:
        print('left in Test/LH:', list(tables))
