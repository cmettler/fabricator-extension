"""Writes through ewiceberg to Fabric's OneLake Iceberg catalog (native Iceberg tables only: the virtual metadata of
Delta tables takes no commits). Every step is read back through ewiceberg AND DuckDB's iceberg extension (Microsoft's
setup: bearer token, vended credentials); the refs are read from the catalog. Only tables named ewice_w_* are
created, and they are dropped at the end. Secret and token never printed.
usage: python -I test/repro/ewiceberg_fabric_write.py <loadable> <dax_secret.sql>"""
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


TOKEN = token()


def refs(name):
    req = urllib.request.Request(
        f'https://onelake.table.fabric.microsoft.com/iceberg/v1/Test/LH.Lakehouse/namespaces/dbo/tables/{name}',
        headers={'Authorization': 'Bearer ' + TOKEN})
    try:
        m = json.load(urllib.request.urlopen(req))['metadata']
        return sorted(m.get('refs', {}).keys()), len(m.get('snapshots', [])), m['format-version']
    except urllib.error.HTTPError as e:
        return e.code


db = duckdb.connect(config={"allow_unsigned_extensions": "true"})
db.execute(f"LOAD '{loadable}'")
db.execute(text)
for s in ("INSTALL avro FROM core", "INSTALL iceberg FROM core", "LOAD iceberg", "INSTALL azure FROM core",
          "LOAD azure", "LOAD httpfs"):
    db.execute(s)
db.execute("CREATE OR REPLACE SECRET onelake_catalog (TYPE ICEBERG, TOKEN ?)", [TOKEN])
db.execute("ATTACH 'Test/LH.Lakehouse' AS fab (TYPE fabricator, PROVIDER 'ewiceberg', "
           "endpoint 'https://onelake.table.fabric.microsoft.com/iceberg', SECRET fabric_sp)")
db.execute("ATTACH 'Test/LH.Lakehouse' AS duckice (TYPE ICEBERG, SECRET onelake_catalog, "
           "ENDPOINT 'https://onelake.table.fabric.microsoft.com/iceberg', ACCESS_DELEGATION_MODE 'vended_credentials', "
           "STAGE_CREATE_TABLES false, DISABLE_MULTI_TABLE_COMMIT true, READ_ONLY true)")
c1 = db.cursor()
c2 = db.cursor()


def run(sql, con=c1, tag='c1'):
    t0 = time.time()
    try:
        r = con.execute(sql).fetchall()
        print(f'ok  {tag} ({time.time() - t0:4.1f}s)', sql[:130], '->', r[:10], flush=True)
        return r
    except Exception as e:
        print(f'ERR {tag} ({time.time() - t0:4.1f}s)', sql[:130], '->', str(e).splitlines()[0][:400], flush=True)
        return None


def both(t):
    a = run(f"SELECT * FROM fab.dbo.{t} ORDER BY ALL", c2, 'c2')
    # DuckDB's extension caches table metadata per transaction; a fresh cursor reads the newest
    b = run(f"SELECT * FROM duckice.dbo.{t} ORDER BY ALL", db.cursor(), 'ice')
    print('     ewiceberg == iceberg extension' if a == b else '     ewiceberg != iceberg extension', refs(t), flush=True)


tables = {'ewice_w_cow': "", 'ewice_w_mor': ", \"write.delete.mode\" = 'merge-on-read', \"write.update.mode\" = "
                                             "'merge-on-read', \"write.merge.mode\" = 'merge-on-read'"}
try:
    for t, props in tables.items():
        print(f'\n== {t}')
        run(f"DROP TABLE IF EXISTS fab.dbo.{t}")
        run(f"CREATE TABLE fab.dbo.{t} (id INTEGER PRIMARY KEY, v VARCHAR, d DATE) WITH (format_version = '2'{props})")
        run(f"INSERT INTO fab.dbo.{t} SELECT i::INTEGER, 'v' || i, DATE '2026-01-01' + i::INTEGER FROM range(1, 7) r(i)")
        both(t)
        run(f"DELETE FROM fab.dbo.{t} WHERE id = 1")
        run(f"UPDATE fab.dbo.{t} SET v = 'upd' WHERE id = 2")
        run(f"UPDATE fab.dbo.{t} SET v = upper(v) WHERE id % 3 = 0")
        run(f"MERGE INTO fab.dbo.{t} USING (SELECT 4 AS id, 'merged' AS v UNION ALL SELECT 9, 'new') s "
            f"ON {t}.id = s.id WHEN MATCHED THEN UPDATE SET v = s.v "
            f"WHEN NOT MATCHED THEN INSERT VALUES (s.id, s.v, DATE '2026-02-02')")
        both(t)
        print('-- explicit transaction: COMMIT')
        run("BEGIN")
        run(f"INSERT INTO fab.dbo.{t} VALUES (20, 'txn', DATE '2026-03-03')")
        run(f"DELETE FROM fab.dbo.{t} WHERE id = 5")
        run(f"UPDATE fab.dbo.{t} SET v = 'TXN' WHERE id = 20")
        run(f"SELECT id, v FROM fab.dbo.{t} ORDER BY id")
        run(f"SELECT id, v FROM fab.dbo.{t} ORDER BY id", c2, 'c2')
        print('     refs during the transaction', refs(t), flush=True)
        run("COMMIT")
        both(t)
        print('-- explicit transaction: ROLLBACK')
        run("BEGIN")
        run(f"INSERT INTO fab.dbo.{t} VALUES (30, 'gone', DATE '2026-04-04')")
        run(f"DELETE FROM fab.dbo.{t} WHERE id = 2")
        run("ROLLBACK")
        both(t)
finally:
    for t in tables:
        run(f"DROP TABLE IF EXISTS fab.dbo.{t}", db.cursor(), 'end')
        print('   after drop', refs(t))
