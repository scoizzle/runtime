#!/usr/bin/env bash
# Functional check of the heavy endpoints (acceptance P2 of the heavy-request study).
# Usage: check_heavy.sh <dotnet-root>/dotnet [ENV=VAL ...]
# Starts the server once with the given environment, then checks:
#  - every heavy endpoint answers 200;
#  - each -scoped twin returns the same bytes as its unscoped endpoint;
#  - bytes allocated per request of /heavy-work, /heavy-sync, /heavy-json (sequential requests,
#    server-side GC.GetTotalAllocatedBytes over the window, so it includes Kestrel and routing).
# Run it under the machine lock (with-build-lock.sh). Exit 0 when every check passes.
set -u
HERE=$(cd "$(dirname "$0")" && pwd)
DOTNET=$1; shift
URL=http://127.0.0.1:5077
WORK=$(mktemp -d)
trap 'kill $PID 2>/dev/null; wait $PID 2>/dev/null; rm -rf "$WORK"' EXIT
env -i PATH="$PATH" HOME="$HOME" ASPNETCORE_URLS=$URL DOTNET_CLI_TELEMETRY_OPTOUT=1 "$@" \
    taskset -c 0-7 "$DOTNET" "$HERE/server/bin/Release/net12.0/Server.dll" > "$WORK/server.log" 2>&1 &
PID=$!
for _ in $(seq 1 300); do curl -sf $URL/ctl/ping >/dev/null && break; sleep 0.2; done
head -1 "$WORK/server.log"
fail=0
for ep in heavy-work heavy-sync heavy-sync-scoped heavy-json heavy-json-scoped json-buf json-scoped; do
    code=$(curl -s -o "$WORK/$ep.body" -w '%{http_code}' $URL/$ep)
    echo "$ep: HTTP $code, $(wc -c < "$WORK/$ep.body") bytes, sha256 $(sha256sum "$WORK/$ep.body" | cut -c1-16)"
    [[ $code == 200 ]] || fail=1
done
for pair in heavy-sync heavy-json json-buf:json-scoped; do
    a=${pair%%:*}; b=${pair#*:}; [[ $a == "$pair" ]] && b=$a-scoped
    if cmp -s "$WORK/$a.body" "$WORK/$b.body"; then echo "same bytes: $a = $b"; else echo "DIFFERENT: $a != $b"; fail=1; fi
done
head -c 300 "$WORK/heavy-work.body"; echo
for ep in heavy-work heavy-sync heavy-json; do
    for _ in $(seq 1 200); do curl -s -o /dev/null $URL/$ep; done   # warm
    curl -s -o /dev/null $URL/ctl/reset
    curl -s $(for _ in $(seq 1 2000); do printf -- '-o /dev/null %s ' $URL/$ep; done)
    curl -s $URL/ctl/dump > "$WORK/dump.json"
    python3 - "$ep" "$WORK/dump.json" <<'EOF' || fail=1
import json, sys
d = json.load(open(sys.argv[2]))
kb = d["bytesPerRequest"] / 1024
print(f"/{sys.argv[1]}: {d['requests']} requests, {kb:.1f} KB allocated per request")
sys.exit(0 if sys.argv[1] != "heavy-work" or 116 <= kb <= 174 else 1)   # /heavy-work: 145 KB +-20%
EOF
done
echo "check_heavy: $([[ $fail == 0 ]] && echo PASS || echo FAIL)"
exit $fail
