#!/usr/bin/env bash
# Writers and one long transaction run while refreshes happen. The temporal MV must equal the view
# AS OF its cursor after every refresh (even mid-workload); both MVs must equal the view at the end.
set -euo pipefail
cd "$(dirname "$0")/../IvmSpike"
B=bin/Release/net10.0/IvmSpike.exe
S="$(cygpath -w "$(cd .. && pwd)/state")"
$B hold --ms 15000 --seed 77 > hold.out 2>&1 &
HOLD=$!
( for i in 1 2 3 4 5 6 7 8; do $B work --txns 40 --ops 4 --seed $((100 + i)); sleep 1; done ) > work.out 2>&1 &
WORK=$!
for i in $(seq 1 10); do
  sleep 2
  c=$($B refresh --mode c --state "$S" | grep -o '"source_rows":[0-9]*\|"cursor":"[^"]*"' | tr '\n' ' ')
  t=$($B refresh --mode t --state "$S" | grep -o '"source_rows":[0-9]*\|"cursor":"[^"]*"\|"note":"[^"]*"' | tr '\n' ' ')
  v=$($B verify --mode t --as-of-cursor)
  echo "$(date -u +%H:%M:%S) c[$c] t[$t] $v"
done
wait $HOLD; wait $WORK
cat hold.out; tail -2 work.out; rm -f hold.out work.out
sleep 1.2
$B refresh --mode c --state "$S" >/dev/null; $B refresh --mode t --state "$S" >/dev/null
$B verify --mode c; $B verify --mode t; $B verify --mode t --as-of-cursor; $B compare
