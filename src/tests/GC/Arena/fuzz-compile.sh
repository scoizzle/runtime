#!/usr/bin/env bash
# Compiles ArenaFuzz.cs against a Core_Root (default Release) into
# artifacts/arena/out/ArenaFuzz.dll. Run from the repo root; MAIN must point
# at the checkout that holds the SDK (.dotnet).
set -euo pipefail
CRR=${CRR:-artifacts/arena/Core_Root_Release}
MAIN=${MAIN:-$PWD}
OUT=${OUT:-artifacts/arena/out/ArenaFuzz.dll}
mkdir -p "$(dirname "$OUT")"
refs=$(for f in $CRR/System.Private.CoreLib.dll $CRR/System.Runtime.dll $CRR/System.*.dll; do echo -r:$f; done | sort -u)
"$MAIN/.dotnet/dotnet" "$(ls "$MAIN"/.dotnet/sdk/*/Roslyn/bincore/csc.dll | head -1)" -nologo -nostdlib -noconfig -o+ -unsafe \
    $refs -out:$OUT src/tests/GC/Arena/ArenaFuzz.cs
