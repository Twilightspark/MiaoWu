#!/usr/bin/env bash
set -euo pipefail
repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
bin="$repo/build/debian/bin"
export MW_TEST_BUS="$bin/mw_system_bus" MW_TEST_GUARD="$bin/mw_process_guard"
logs="$repo/build/logs/C02-skill"
mkdir -p "$logs"
for i in {1..5}; do
    "$bin/test_skill" -o "$logs/seq-$i.txt,txt"
done
pids=()
for i in {1..5}; do
    "$bin/test_skill" -o "$logs/par-$i.txt,txt" &
    pids+=("$!")
done
status=0
for pid in "${pids[@]}"; do
    wait "$pid" || status=1
done
exit "$status"
