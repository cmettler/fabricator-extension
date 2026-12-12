#!/usr/bin/env bash
# A group appears and disappears again: the MERGE's delete path.
set -euo pipefail
cd "$(dirname "$0")/../IvmSpike"
B=bin/Release/net10.0/IvmSpike.exe
S="$(cygpath -w "$(cd .. && pwd)/state")"
q() { MSYS_NO_PATHCONV=1 docker exec mssql-fabricator /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$SA_PW" -C -b -d IvmSpike -Q "$1" >/dev/null; }
both() { q "SET XACT_ABORT ON; BEGIN TRAN; ${1//@S@/c} ${1//@S@/t} COMMIT"; }
both "INSERT @S@.customers VALUES (900001, N'tiny'); INSERT @S@.orders VALUES (900001, 900001, N'north', 1.25), (900002, 900001, N'south', 2.50);"
sleep 1.2
for m in c t; do echo "add $m $($B refresh --mode $m --state "$S" | grep -o '"upserts":[0-9]*,"deletes":[0-9]*')"; done
$B verify --mode c; $B verify --mode t; $B compare
both "DELETE @S@.orders WHERE id = 900002; UPDATE @S@.customers SET segment = N'tinier' WHERE cust = 900001;"
sleep 1.2
for m in c t; do echo "move $m $($B refresh --mode $m --state "$S" | grep -o '"upserts":[0-9]*,"deletes":[0-9]*')"; done
$B verify --mode c; $B verify --mode t; $B compare
both "DELETE @S@.customers WHERE cust = 900001;"
sleep 1.2
for m in c t; do echo "drop $m $($B refresh --mode $m --state "$S" | grep -o '"upserts":[0-9]*,"deletes":[0-9]*')"; done
$B verify --mode c; $B verify --mode t; $B compare
q "SELECT 1" && MSYS_NO_PATHCONV=1 docker exec mssql-fabricator /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$SA_PW" -C -h -1 -W -d IvmSpike -Q "SET NOCOUNT ON; SELECT 'tiny groups in mv_c', COUNT(*) FROM ivm.mv_c WHERE segment LIKE N'tin%'; SELECT 'tiny groups in mv_t', COUNT(*) FROM ivm.mv_t WHERE segment LIKE N'tin%'"
