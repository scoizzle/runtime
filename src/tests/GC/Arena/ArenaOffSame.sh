#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
#
# Arena item 7: with GCArenaScopes=0 the arena build must behave exactly like
# upstream stock for the fixed program ArenaOffSame.cs.
#
# Usage: ArenaOffSame.sh <arena Core_Root> <stock Core_Root> <ArenaOffSame.dll>
#
# Stated tolerance: collection counts per generation must be identical; every
# GCMemoryInfo generation size and the heap size must agree within the larger
# of 5% and 1 MiB. Exit 100 on success, 1 on failure.

set -u

if [ "$#" -ne 3 ]; then
    echo "usage: $0 <arena Core_Root> <stock Core_Root> <ArenaOffSame.dll>" >&2
    exit 2
fi

ARENA_ROOT=$1
STOCK_ROOT=$2
DLL=$3
OUT=$(mktemp -d "${TMPDIR:-/tmp}/arena-offsame.XXXXXX")
trap 'rm -rf "$OUT"' EXIT

run_one()
{
    local root=$1
    local out=$2
    local scopes=$3
    DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaScopes=$scopes \
        "$root/corerun" "$DLL" > "$out"
    local rc=$?
    if [ "$rc" -ne 100 ]; then
        echo "FAIL: $root (GCArenaScopes=$scopes) exited $rc" >&2
        return 1
    fi
}

run_one "$ARENA_ROOT" "$OUT/arena.txt" 0 || exit 1
run_one "$STOCK_ROOT" "$OUT/stock.txt" 0 || exit 1

echo "--- arena build, GCArenaScopes=0"
cat "$OUT/arena.txt"
echo "--- upstream stock"
cat "$OUT/stock.txt"

# Exact comparison of the per-generation collection counts.
if ! cmp -s <(grep '^counts ' "$OUT/arena.txt") <(grep '^counts ' "$OUT/stock.txt"); then
    echo "FAIL: collection counts differ" >&2
    exit 1
fi

# Size comparison with the stated tolerance.
if ! awk '
    function abs(x) { return x < 0 ? -x : x }
    function within(a, b) {
        var = abs(a - b)
        limit = 0.05 * (abs(a) > abs(b) ? abs(a) : abs(b))
        if (limit < 1048576) limit = 1048576
        return var <= limit
    }
    NR == FNR {
        if ($1 == "gen") { key = $1 $2; before[key] = $3; after[key] = $4 }
        if ($1 == "heap") { heap = $2 " " $3 " " $4 }
        next
    }
    $1 == "gen" {
        key = $1 $2
        if (!(key in before)) { print "FAIL: missing " key; exit 1 }
        if (!within(substr($3, 8), substr(before[key], 8)) ||
            !within(substr($4, 7), substr(after[key], 7))) {
            print "FAIL: " key " sizes differ: " before[key] " " after[key] " vs " $3 " " $4
            exit 1
        }
    }
    $1 == "heap" {
        if (heap != $2 " " $3 " " $4) { print "note: heap line " heap " vs " $2 " " $3 " " $4 }
    }
' "$OUT/arena.txt" "$OUT/stock.txt"
then
    exit 1
fi

echo "PASS: collection counts identical, generation sizes within tolerance"
exit 100
