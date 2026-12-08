"""Writes to a UniForm Delta table on OneLake (the ewuni_* tables delta_uniform_fabric.py leaves in Test/LH): one INSERT
per table through the Delta provider, then (unless --no-wait) waits until OneLake's Iceberg metadata names the new
Delta version and compares OneLake's catalog (through ewiceberg) with the Delta provider. Run once with a payload
whose provider refuses the write (no converter, no allowance: the control) and once with one that allows it on
OneLake. Secret and token never printed.
usage: FABRICATOR_MANAGED_DIR=<payload> python -I test/repro/delta_uniform_fabric_allow.py <loadable> <dax_secret.sql>
       <marker> [--no-wait]"""
import json
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

import duckdb

loadable, sf, marker = sys.argv[1:4]
wait = '--no-wait' not in sys.argv
text = open(sf, encoding='utf-8').read()
f = {k: re.search(rf"{k}\s+'([^']*)'", text).group(1) for k in ('TENANT_ID', 'CLIENT_ID', 'CLIENT_SECRET')}


def token():
    form = urllib.parse.urlencode({'grant_type': 'client_credentials', 'client_id': f['CLIENT_ID'],
                                   'client_secret': f['CLIENT_SECRET'],
                                   'scope': 'https://storage.azure.com/.default'}).encode()
    return json.load(urllib.request.urlopen(urllib.request.Request(
        f"https://login.microsoftonline.com/{f['TENANT_ID']}/oauth2/v2.0/token", data=form)))['access_token']


def xtable_source(name):
    req = urllib.request.Request(
        f'https://onelake.table.fabric.microsoft.com/iceberg/v1/Test/LH.Lakehouse/namespaces/dbo/tables/{name}',
        headers={'Authorization': 'Bearer ' + token()})
    try:
        props = json.load(urllib.request.urlopen(req))['metadata'].get('properties', {})
        return int(json.loads(props.get('XTABLE_METADATA', '{}')).get('sourceIdentifier', -1))
    except urllib.error.HTTPError as e:
        return f'HTTP {e.code}'


con = duckdb.connect(config={"allow_unsigned_extensions": "true"})
con.execute(f"LOAD '{loadable}'")
con.execute(text)
for s in ("INSTALL avro FROM core", "LOAD avro"):
    con.execute(s)
con.execute("ATTACH 'abfss://Test@onelake.dfs.fabric.microsoft.com/LH.Lakehouse/Tables' AS lake "
            "(TYPE fabricator, PROVIDER 'delta', SECRET fabric_sp, READ_ONLY false)")
tables = ['ewuni_p', 'ewuni_np']
written = {}
for t in tables:
    try:
        con.execute(f"INSERT INTO lake.dbo.{t} VALUES (300, 'b', '{marker}', 7.00)")
        written[t] = True
        print(t, 'INSERT ok', flush=True)
    except Exception as e:
        print(t, 'INSERT REFUSED:', str(e).splitlines()[0][:400], flush=True)
if wait and written:
    con.execute("ATTACH 'Test/LH.Lakehouse' AS fab (TYPE fabricator, PROVIDER 'ewiceberg', "
                "endpoint 'https://onelake.table.fabric.microsoft.com/iceberg', SECRET fabric_sp, READ_ONLY true)")
    for t in written:
        # the Delta version just committed: the number of commit files minus one
        latest = con.execute(
            f"SELECT count(*) - 1 FROM glob('abfss://Test@onelake.dfs.fabric.microsoft.com/LH.Lakehouse/Tables/dbo/"
            f"{t}/_delta_log/*.json')").fetchone()[0]
        t0 = time.time()
        src = xtable_source(t)
        while src != latest and time.time() - t0 < 600:
            time.sleep(10)
            src = xtable_source(t)
        print(t, f'OneLake converted Delta v{src} (latest v{latest}) after {time.time() - t0:.0f}s', flush=True)
        con.execute("SELECT fabricator_refresh_cache('fab')")
        got = con.execute(f"SELECT count(*), count(*) FILTER (WHERE s = '{marker}') FROM fab.dbo.{t}").fetchone()
        want = con.execute(f"SELECT count(*), count(*) FILTER (WHERE s = '{marker}') FROM lake.dbo.{t}").fetchone()
        print(t, 'OneLake catalog (rows, marker rows)', got, '| delta', want, flush=True)
