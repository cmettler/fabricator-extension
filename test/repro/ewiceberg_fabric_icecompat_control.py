"""Control on Fabric: partitioned Delta tables with IcebergCompat V2 / V3, written by the Delta provider into Test/LH
(dbo). Waits for OneLake's virtual Iceberg metadata, prints the manifests' partition values and the data files' leaves
(with field ids), reads through ewiceberg (values and a filter), then DROPS the tables. Secret and token never printed.
usage: python -I test/repro/ewiceberg_fabric_icecompat_control.py <loadable> <dax_secret.sql>"""
import json
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

import duckdb

loadable, sf = sys.argv[1:3]
text = open(sf, encoding='utf-8').read()
f = {k: re.search(rf"{k}\s+'([^']*)'", text).group(1) for k in ('TENANT_ID', 'CLIENT_ID', 'CLIENT_SECRET')}


def token():
    form = urllib.parse.urlencode({'grant_type': 'client_credentials', 'client_id': f['CLIENT_ID'],
                                   'client_secret': f['CLIENT_SECRET'],
                                   'scope': 'https://storage.azure.com/.default'}).encode()
    return json.load(urllib.request.urlopen(urllib.request.Request(
        f"https://login.microsoftonline.com/{f['TENANT_ID']}/oauth2/v2.0/token", data=form)))['access_token']


def meta(name):
    req = urllib.request.Request(
        f'https://onelake.table.fabric.microsoft.com/iceberg/v1/Test/LH.Lakehouse/namespaces/dbo/tables/{name}',
        headers={'Authorization': 'Bearer ' + token()})
    try:
        return json.load(urllib.request.urlopen(req))['metadata']
    except urllib.error.HTTPError as e:
        return e.code


con = duckdb.connect(config={"allow_unsigned_extensions": "true"})
con.execute(f"LOAD '{loadable}'")
con.execute(text)
for s in ("INSTALL avro FROM core", "LOAD avro", "INSTALL azure FROM core", "LOAD azure"):
    con.execute(s)
con.execute("ATTACH 'abfss://Test@onelake.dfs.fabric.microsoft.com/LH.Lakehouse/Tables' AS lake "
            "(TYPE fabricator, PROVIDER 'delta', SECRET fabric_sp, READ_ONLY false)")
tables = {
    'ewice_ctl_compat_v2': "iceberg_compat = 'v2', deletion_vectors = false",
    'ewice_ctl_compat_v3': "iceberg_compat = 'v3'",
}
base = 'abfss://Test@onelake.dfs.fabric.microsoft.com/LH.Lakehouse/Tables/dbo'
try:
    for t, opts in tables.items():
        con.execute(f"DROP TABLE IF EXISTS lake.dbo.{t}")
        con.execute(f"CREATE TABLE lake.dbo.{t} (id INTEGER, p VARCHAR) PARTITIONED BY (p) WITH ({opts})")
        con.execute(f"INSERT INTO lake.dbo.{t} SELECT i::INTEGER, chr((97 + i % 3)::INTEGER) FROM range(6) r(i)")
        print(t, 'written', con.execute(f"SELECT p, count(*) FROM lake.dbo.{t} GROUP BY p ORDER BY p").fetchall(),
              flush=True)
    t0 = time.time()
    synced = {}
    while len(synced) < len(tables) and time.time() - t0 < 900:
        for t in tables:
            if t in synced:
                continue
            m = meta(t)
            if isinstance(m, dict) and m.get('current-snapshot-id') is not None:
                synced[t] = m
                print(t, f'iceberg metadata after {time.time() - t0:.0f}s', flush=True)
        if len(synced) < len(tables):
            time.sleep(15)
    con.execute("ATTACH 'Test/LH.Lakehouse' AS fab (TYPE fabricator, PROVIDER 'ewiceberg', "
                "endpoint 'https://onelake.table.fabric.microsoft.com/iceberg', SECRET fabric_sp, READ_ONLY true)")
    for t, m in synced.items():
        print(f'\n== {t} ({tables[t]})')
        print('   name-mapping', json.loads(m['properties'].get('schema.name-mapping.default', '[]')))
        try:
            log = con.execute(f"SELECT content FROM read_text('{base}/{t}/metadata/latest_conversion_log.txt')").fetchone()[0]
            print('   conversion log:', ' | '.join(l.strip() for l in log.strip().splitlines()[:8]))
        except Exception as e:
            print('   conversion log: n/a', str(e).splitlines()[0][:120])
        leaves = con.execute(f"SELECT list(DISTINCT name || ':' || coalesce(field_id::VARCHAR, '-') ORDER BY name || ':' || coalesce(field_id::VARCHAR, '-')) "
                             f"FROM parquet_schema('{base}/{t}/**/*.parquet') WHERE num_children IS NULL").fetchall()
        print('   data file leaves (name:field_id)', leaves)
        cur = next(s for s in m['snapshots'] if s['snapshot-id'] == m['current-snapshot-id'])
        ml = re.sub(r'^abfs://', 'abfss://', cur['manifest-list'])
        for path, spec in con.execute(f"SELECT manifest_path, partition_spec_id FROM read_avro('{ml}')").fetchall():
            mp = re.sub(r'^abfs://', 'abfss://', path)
            parts = con.execute(f"SELECT data_file.partition, data_file.record_count FROM read_avro('{mp}')").fetchall()
            print('   manifest spec', spec, 'partition values', parts)
        print('   ewiceberg', con.execute(f"SELECT p, count(*) FROM fab.dbo.{t} GROUP BY p ORDER BY p").fetchall())
        print("   ewiceberg WHERE p = 'a'", con.execute(f"SELECT count(*) FROM fab.dbo.{t} WHERE p = 'a'").fetchall())
        print("   delta     WHERE p = 'a'", con.execute(f"SELECT count(*) FROM lake.dbo.{t} WHERE p = 'a'").fetchall())
    for t in tables:
        if t not in synced:
            print(t, 'NO iceberg metadata within 900 s:', meta(t))
finally:
    for t in tables:
        con.execute(f"DROP TABLE IF EXISTS lake.dbo.{t}")
    print('dropped', list(tables))
