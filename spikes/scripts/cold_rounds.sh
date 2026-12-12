#!/usr/bin/env bash
# Cold refreshes: each refresh is its own process (restore, read, step, MERGE, snapshot).
# Usage: IVM_SPIKE_DSN=... cold_rounds.sh <rounds> <txns> <ops>
set -euo pipefail
cd "$(dirname "$0")/../IvmSpike"
B=bin/Release/net10.0/IvmSpike.exe
S="$(cygpath -w "$(cd .. && pwd)/state")"
for r in $(seq 1 "${1:-5}"); do
  $B work --txns "${2:-100}" --ops "${3:-5}" --seed "$r"
  sleep 1.2   # the temporal bound trails now by 1 s
  echo "round $r c $($B refresh --mode c --state "$S")"
  echo "round $r t $($B refresh --mode t --state "$S")"
  $B verify --mode c
  $B verify --mode t
  $B verify --mode t --as-of-cursor
  $B compare
done
