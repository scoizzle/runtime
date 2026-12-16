#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
#
# Arena items 1 and 2: the cost of the arena feature when no scope is open.
#
# Usage: ArenaOffCost.sh <arena Core_Root> <stock Core_Root> <bench directory>
#
# Runs ArenaBulkCopyBench and ArenaStoreBench in three processes each: the
# arena build with GCArenaScopes=0, the arena build with GCArenaScopes=1 and no
# scope open, and upstream stock. Each process prints its own ns figure; this
# script only runs them (one at a time, timed runs belong under the machine
# lock) and prints the three lines together.

set -u

if [ "$#" -ne 3 ]; then
    echo "usage: $0 <arena Core_Root> <stock Core_Root> <bench directory>" >&2
    exit 2
fi

ARENA_ROOT=$1
STOCK_ROOT=$2
BENCH_DIR=$3

run_one()
{
    local bench=$1
    local root=$2
    local scopes=$3
    echo "[$bench GCArenaScopes=$scopes $root]"
    DOTNET_gcServer=0 DOTNET_gcConcurrent=0 DOTNET_GCArenaScopes=$scopes \
        "$root/corerun" "$BENCH_DIR/$bench.dll"
    local rc=$?
    if [ "$rc" -ne 100 ]; then
        echo "FAIL: $bench exited $rc" >&2
        return 1
    fi
}

for bench in ArenaBulkCopyBench ArenaStoreBench
do
    run_one "$bench" "$ARENA_ROOT" 0 || exit 1
    run_one "$bench" "$ARENA_ROOT" 1 || exit 1
    run_one "$bench" "$STOCK_ROOT" 0 || exit 1
done
exit 100
