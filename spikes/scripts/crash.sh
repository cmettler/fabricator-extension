#!/usr/bin/env bash
# A refresh dies after the target committed (MERGE + cursor) and before the state snapshot.
# The next run restores the older state, re-reads from its cursor, and re-applies.
set -euo pipefail
cd "$(dirname "$0")/../IvmSpike"
B=bin/Release/net10.0/IvmSpike.exe
S="$(cygpath -w "$(cd .. && pwd)/state")"
for m in c t; do
  $B work --txns 60 --ops 5 --seed 300; sleep 1.2
  echo "$m crash: $($B refresh --mode $m --state "$S" --crash-after-apply | grep -o '"cursor":"[^"]*"\|"crashed_after_apply":true' | tr '\n' ' ')"
  $B work --txns 60 --ops 5 --seed 301; sleep 1.2
  echo "$m after: $($B refresh --mode $m --state "$S" | grep -o '"target_ahead_of_state":[a-z]*\|"source_rows":[0-9]*\|"cursor":"[^"]*"' | tr '\n' ' ')"
  $B verify --mode $m
done
# the other mode caught up too, then both equal
for m in c t; do $B refresh --mode $m --state "$S" >/dev/null; done
$B verify --mode c; $B verify --mode t; $B compare
