"""Fabric's OneLake Iceberg catalog (virtual Iceberg over Delta, written by XTable) through ewiceberg, compared with
the Delta provider AT the Delta version the Iceberg metadata was synced from (XTABLE_METADATA.sourceIdentifier) and
at latest. The secret comes from dax_secret.sql (executed, never printed).
usage: python -I test/repro/ewiceberg_fabric_read.py <loadable> <dax_secret.sql> <workspace> <lakehouse> [schema.table ...]
       a table spec ending in '#count' is compared by count and a hash aggregate only"""
import json
import re
import sys
import time
import urllib.parse
import urllib.request

import duckdb

loadable, secret_file, ws, lh = sys.argv[1:5]
tables = sys.argv[5:]
text = open(secret_file, encoding='utf-8').read()
field = {k: re.search(rf"{k}\s+'([^']*)'", text).group(1) for k in ('TENANT_ID', 'CLIENT_ID', 'CLIENT_SECRET')}
form = urllib.parse.urlencode({
    'grant_type': 'client_credentials', 'client_id': field['CLIENT_ID'], 'client_secret': field['CLIENT_SECRET'],
    'scope': 'https://storage.azure.com/.default'}).encode()
with urllib.request.urlopen(urllib.request.Request(
        f"https://login.microsoftonline.com/{field['TENANT_ID']}/oauth2/v2.0/token", data=form)) as r:
    token = json.load(r)['access_token']
BASE = 'https://onelake.table.fabric.microsoft.com/iceberg'
prefix = urllib.parse.quote(f'{ws}/{lh}.Lakehouse', safe='/')


def rest_meta(schema, name):
    req = urllib.request.Request(f'{BASE}/v1/{prefix}/namespaces/{schema}/tables/{urllib.parse.quote(name)}',
                                 headers={'Authorization': f'Bearer {token}'})
    with urllib.request.urlopen(req) as r:
        return json.load(r)['metadata']


con = duckdb.connect(config={"allow_unsigned_extensions": "true"})
con.execute(f"LOAD '{loadable}'")
con.execute(text)


def run(sql, show=True):
    t0 = time.time()
    try:
        r = con.execute(sql).fetchall()
        if show:
            print(f'ok   ({time.time() - t0:5.1f}s)', sql[:140], '->', r[:6], flush=True)
        return r
    except Exception as e:
        print(f'ERR  ({time.time() - t0:5.1f}s)', sql[:140], '->', str(e).splitlines()[0][:400], flush=True)
        return None


run(f"ATTACH '{ws}/{lh}.Lakehouse' AS fab (TYPE fabricator, PROVIDER 'ewiceberg', "
    f"endpoint 'https://onelake.table.fabric.microsoft.com/iceberg', SECRET fabric_sp, READ_ONLY true)")
run(f"ATTACH 'abfss://{ws}@onelake.dfs.fabric.microsoft.com/{lh}.Lakehouse/Tables' AS lake "
    f"(TYPE fabricator, PROVIDER 'delta', SECRET fabric_sp, READ_ONLY true)")
summary = []
for spec in tables:
    count_only = spec.endswith('#count')
    spec = spec.removesuffix('#count')
    schema, name = spec.split('.', 1)
    q = f'{schema}."{name}"'
    print(f'\n== {spec}')
    m = rest_meta(schema, name)
    xt = json.loads(m.get('properties', {}).get('XTABLE_METADATA', '{}') or '{}')
    v = xt.get('sourceIdentifier')
    snaps = len(m.get('snapshots', []))
    deletes = [s['summary'].get('total-delete-files') for s in m.get('snapshots', [])][-1:] if snaps else []
    print(f'     iceberg: format {m["format-version"]}, snapshots {snaps}, delete files {deletes}, '
          f'synced from delta version {v} at {xt.get("lastInstantSynced")}')
    ew = run(f"SELECT count(*) FROM fab.{q}")
    latest = run(f"SELECT count(*) FROM lake.{q}")
    at = run(f"SELECT count(*) FROM lake.{q} AT (VERSION => {v})") if v is not None else None
    ref = f"lake.{q} AT (VERSION => {v})" if v is not None and at is not None else f"lake.{q}"
    verdict = 'ERR'
    if ew is not None and (at or latest):
        if count_only:
            cols = run(f"SELECT count(*), sum(hash(t)) FROM (SELECT * FROM fab.{q}) t")
            colsd = run(f"SELECT count(*), sum(hash(t)) FROM (SELECT * FROM {ref}) t")
            verdict = 'SAME' if cols is not None and cols == colsd else 'DIFFERENT'
        else:
            x = run(f"SELECT count(*) FROM (SELECT * FROM fab.{q} EXCEPT ALL SELECT * FROM {ref})")
            y = run(f"SELECT count(*) FROM (SELECT * FROM {ref} EXCEPT ALL SELECT * FROM fab.{q})")
            verdict = 'SAME' if x == [(0,)] and y == [(0,)] else ('DIFFERENT' if x is not None and y is not None else 'ERR')
    print(f'     ewiceberg vs delta at the synced version: {verdict}; '
          f'counts ew {ew}, delta@{v} {at}, delta latest {latest}')
    summary.append((spec, verdict, ew, at, latest, v))
print('\nSUMMARY')
for s in summary:
    print('  ', s)
