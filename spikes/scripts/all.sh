#!/usr/bin/env bash
# Every scenario in order on a fresh database. Needs IVM_SPIKE_DSN and SA_PW (the rig's sa).
set -euo pipefail
D="$(cd "$(dirname "$0")" && pwd)"
cd "$D/../IvmSpike"
dotnet build -c Release 2>&1 | grep -E " error |Build succeeded" | sort -u
B=bin/Release/net10.0/IvmSpike.exe
S="$(cygpath -w "$(cd .. && pwd)/state")"
echo "== setup + initial load"; $B setup --state "$S"
echo "initial c $($B refresh --mode c --state "$S")"
echo "initial t $($B refresh --mode t --state "$S")"
$B verify --mode c; $B verify --mode t; $B verify --mode t --as-of-cursor; $B compare
echo "== cold rounds"; bash "$D/cold_rounds.sh" 5 100 5
echo "== group appears, moves, disappears"; bash "$D/group_delete.sh"
echo "== concurrent writers + long transaction"; bash "$D/concurrent.sh"
echo "== crash between MERGE and snapshot"; bash "$D/crash.sh"
echo "== warm (one process)"
$B loop --mode c --rounds 5 --txns 100 --ops 5 --seed 400 --state "$S"
$B loop --mode t --rounds 5 --txns 100 --ops 5 --seed 500 --state "$S"
