"""Creates two native Iceberg tables (format v2) with every type ewiceberg writes, in Test/LH (dbo), one without and
one with partitions, and KEEPS them (for the Fabric UI: SQL analytics endpoint, Spark). Then waits for OneLake's
virtual Delta metadata, prints its conversion log, and reads the tables back through the Delta provider.
Secret never printed. usage: python -I test/repro/ewiceberg_fabric_types.py <loadable> <dax_secret.sql>"""
import sys
import time

import duckdb

loadable, sf = sys.argv[1:3]
con = duckdb.connect(config={"allow_unsigned_extensions": "true"})
con.execute(f"LOAD '{loadable}'")
con.execute(open(sf, encoding='utf-8').read())
for s in ("INSTALL azure FROM core", "LOAD azure"):
    con.execute(s)
con.execute("ATTACH 'Test/LH.Lakehouse' AS fab (TYPE fabricator, PROVIDER 'ewiceberg', "
            "endpoint 'https://onelake.table.fabric.microsoft.com/iceberg', SECRET fabric_sp)")


def run(sql):
    t0 = time.time()
    try:
        r = con.execute(sql).fetchall()
        print(f'ok  ({time.time() - t0:4.1f}s)', sql[:150].replace('\n', ' '), '->', r[:12], flush=True)
        return r
    except Exception as e:
        print(f'ERR ({time.time() - t0:4.1f}s)', sql[:150].replace('\n', ' '), '->', str(e).splitlines()[0][:500], flush=True)
        return None


COLUMNS = """
    id INTEGER,
    cat VARCHAR,
    c_boolean BOOLEAN,
    c_tinyint TINYINT,
    c_smallint SMALLINT,
    c_int INTEGER,
    c_bigint BIGINT,
    c_float FLOAT,
    c_double DOUBLE,
    c_decimal_9_2 DECIMAL(9,2),
    c_decimal_18_4 DECIMAL(18,4),
    c_decimal_38_10 DECIMAL(38,10),
    c_date DATE,
    c_time TIME,
    c_timestamp TIMESTAMP,
    c_timestamptz TIMESTAMPTZ,
    c_string VARCHAR,
    c_uuid UUID,
    c_binary BLOB,
    c_struct STRUCT(a INTEGER, b VARCHAR),
    c_list INTEGER[],
    c_map MAP(VARCHAR, INTEGER),
    c_list_of_struct STRUCT(k VARCHAR, v DOUBLE)[]
"""
ROWS = """
(1, 'A', true, 1, 100, 1000, 10000000000, 1.5, 2.25, 1234.56, 12345678.9012, 1234567890123456789012345678.0123456789,
 DATE '2024-01-15', TIME '08:30:00', TIMESTAMP '2024-01-15 08:30:00.123456', TIMESTAMPTZ '2024-01-15 08:30:00.123456+00',
 'hello', '0e984725-c51c-4bf4-9960-e1c80e27aba0', '\\x01\\x02\\x03'::BLOB, {'a': 1, 'b': 'x'}, [1, 2, 3],
 MAP {'k1': 1, 'k2': 2}, [{'k': 'p', 'v': 0.5}]),
(2, 'A', false, -128, -32768, -2147483648, -9223372036854775808, -0.0, -1e300, -9999999.99, -99999999999999.9999,
 -9999999999999999999999999999.9999999999, DATE '1900-02-28', TIME '00:00:00', TIMESTAMP '1969-12-31 23:59:59.999999',
 TIMESTAMPTZ '1969-12-31 23:59:59.999999+00', 'Grüße 🚀 日本', '00000000-0000-0000-0000-000000000000', ''::BLOB,
 {'a': NULL, 'b': NULL}, [], MAP {}, []),
(3, 'B', true, 127, 32767, 2147483647, 9223372036854775807, 3.4028235e38, 1.7976931348623157e308, 9999999.99,
 99999999999999.9999, 9999999999999999999999999999.9999999999, DATE '9999-12-31', TIME '23:59:59.999999',
 TIMESTAMP '2262-04-11 23:47:16.854775', TIMESTAMPTZ '2262-04-11 23:47:16.854775+00', '', 'ffffffff-ffff-ffff-ffff-ffffffffffff',
 '\\xFF'::BLOB, {'a': 2147483647, 'b': ''}, [NULL, 5], MAP {'only': NULL}, [{'k': NULL, 'v': NULL}]),
(4, 'B', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL,
 NULL, NULL, NULL),
(5, 'C', false, 5, 500, 5000, 50000, 0.1, 0.1, 0.01, 0.0001, 0.0000000001, DATE '2025-06-30', TIME '12:00:00',
 TIMESTAMP '2025-06-30 12:00:00', TIMESTAMPTZ '2025-06-30 14:00:00+02', 'line1' || chr(10) || 'line2', '123e4567-e89b-12d3-a456-426614174000',
 '\\x00\\x00'::BLOB, {'a': 5, 'b': 'five'}, [5, 5, 5], MAP {'a': 1}, [{'k': 'a', 'v': 1.0}, {'k': 'b', 'v': 2.0}]),
(6, 'C', true, 6, 600, 6000, 60000, 6.5, 6.5, 6.50, 6.5000, 6.5000000000, DATE '2025-06-30', TIME '18:45:30.5',
 TIMESTAMP '2025-06-30 18:45:30.5', TIMESTAMPTZ '2025-06-30 18:45:30.5+00', 'it''s "quoted"', '6a7b8c9d-0000-4000-8000-000000000006',
 '\\x06'::BLOB, {'a': 6, 'b': 'six'}, [6], MAP {'x': 6, 'y': 66}, [{'k': 'six', 'v': 6.6}])
"""

tables = {'ewice_types': '', 'ewice_types_part': 'PARTITIONED BY (cat, day(c_timestamptz))'}
for t, part in tables.items():
    print(f'\n== {t}')
    run(f"DROP TABLE IF EXISTS fab.dbo.{t}")
    run(f"CREATE TABLE fab.dbo.{t} ({COLUMNS}) {part} WITH (format_version = '2')")
    run(f"INSERT INTO fab.dbo.{t} VALUES {ROWS}")
    run(f"SELECT count(*), count(DISTINCT cat) FROM fab.dbo.{t}")
    run(f"SELECT column_name, column_type FROM (DESCRIBE fab.dbo.{t})")

base = 'abfss://Test@onelake.dfs.fabric.microsoft.com/LH.Lakehouse/Tables/dbo'
t0 = time.time()
logs = {}
while len(logs) < len(tables) and time.time() - t0 < 300:
    for t in tables:
        if t in logs:
            continue
        try:
            text = con.execute(f"SELECT content FROM read_text('{base}/{t}/_delta_log/latest_conversion_log.txt')").fetchone()[0]
            logs[t] = text
            print(f'\n{t}: conversion log after {time.time() - t0:.0f}s:\n{text.strip()}', flush=True)
        except Exception:
            pass
    if len(logs) < len(tables):
        time.sleep(10)
for t in tables:
    if t not in logs:
        print(f'{t}: no conversion log within 300 s')

con.execute("ATTACH 'abfss://Test@onelake.dfs.fabric.microsoft.com/LH.Lakehouse/Tables' AS lake "
            "(TYPE fabricator, PROVIDER 'delta', SECRET fabric_sp, READ_ONLY true)")
for t in tables:
    print(f'\n== {t} through the Delta provider (OneLake\'s virtual Delta log)')
    run(f"SELECT column_name, column_type FROM (DESCRIBE lake.dbo.{t})")
    # OneLake's Delta view drops TIME columns and adds partition_col_<TRANSFORM>_<column> for a temporal transform
    ice = [r[0] for r in con.execute(f"SELECT column_name FROM (DESCRIBE fab.dbo.{t})").fetchall()]
    delta = {r[0] for r in con.execute(f"SELECT column_name FROM (DESCRIBE lake.dbo.{t})").fetchall()}
    print('   only in iceberg:', [c for c in ice if c not in delta], ' only in delta:', sorted(delta - set(ice)))
    sel = ', '.join(f'"{c}"' for c in ice if c in delta)
    run(f"SELECT count(*) FROM lake.dbo.{t}")
    run(f"SELECT count(*) FROM (SELECT {sel} FROM fab.dbo.{t} EXCEPT ALL SELECT {sel} FROM lake.dbo.{t})")
    run(f"SELECT count(*) FROM (SELECT {sel} FROM lake.dbo.{t} EXCEPT ALL SELECT {sel} FROM fab.dbo.{t})")
    run(f"SELECT cat, count(*) FROM lake.dbo.{t} GROUP BY cat ORDER BY cat")
