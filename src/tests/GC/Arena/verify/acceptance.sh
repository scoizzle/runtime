#!/usr/bin/env bash
# Arena scope acceptance run: one table for every command the final verification runs.
#
# Usage:
#   acceptance.sh --commit <sha> --release-root <dir> --checked-root <dir> [options]
#
# Required:
#   --commit SHA            the commit under test (stamped into both runtime roots)
#   --release-root DIR      a runnable Core_Root for that commit, Release build
#   --checked-root DIR      a runnable Core_Root for that commit, Checked build
#
# Options:
#   --work DIR              evidence directory (default: <repo>/artifacts/arena/acceptance/<sha11>)
#   --baseline-gc FILE      GC-tree baseline TSV (default: <work>/baseline/gc.tsv)
#   --baseline-jit FILE     JIT-tree baseline TSV (default: <work>/baseline/jit.tsv)
#   --stress-rounds N       stress loop length in rounds (default: 3; each round is 3 Checked runs)
#   --record-baseline       write the two baseline files from this run instead of comparing to them
#   --no-trees              skip the repository GC and JIT tree rows (not an acceptance run)
#   --tests-root DIR        a built test root holding the GC and JIT trees: the two tree builds are not
#                           run. The test runner only runs tests from <repo>/artifacts/tests/coreclr/
#                           <os>.<arch>.<config>, so DIR must be that directory or what it links to.
#   --only REGEX            run only the rows whose name matches REGEX (grep -E), plus every compile
#                           row. For re-running rows that failed; not an acceptance run, and the
#                           summary says so. The evidence directory defaults to <sha11>-only.
#   --jobs N                run the rows that only say pass or fail up to N at a time (default 1:
#                           every row alone, as before). With N > 1 those rows take the machine lock
#                           shared (<lock> --shared; the test trees --shared-long, one tree run at a
#                           time per tree, the GC and the JIT tree alongside; the shared rows then take
#                           the other N - 2 slots). The rows whose verdict
#                           depends on collection timing still run alone, after the shared ones:
#                           ArenaFoldPressure, ArenaRouting, ArenaCloseCheck, ArenaBgc*,
#                           ArenaHeapCount, ArenaCollectionFolds, ArenaEnterQuantum,
#                           ArenaRegionDemand and the GC-stress rounds. A shared row that fails is run
#                           once more alone; the table keeps both rows, and the first one still
#                           counts as FAIL. The table has the same rows in the same order as with
#                           --jobs 1, and its header line says which N it was made with.
#   --dry-run               print every command, run nothing, write nothing
#
# The table is <work>/results.tsv: row, exit, expected, verdict, note, last output line.
# Every command takes the machine lock exclusively:
#   <lock> bash -c '<command>'
# The lock is required: set ARENA_LOCK to the machine's with-build-lock.sh.
#
# Environment the script accepts:
#   ARENA_LOCK          path to with-build-lock.sh
#   ARENA_DOTNET_DIR    directory holding the dotnet host and SDK (default: <repo>/.dotnet)
#
# Expected exit codes:
#   100  every arena test program
#     1  ArenaHeapCount under workstation GC: it refuses to run, because it needs server GC
#     0  compile, test-tree builds, test-tree runs, and baseline comparisons
#
# Verdicts: PASS, FAIL, and N/A for a row that cannot apply in its configuration. N/A is decided from the
# row's own log, with the reason in the note and in the summary (see row and na_notify_bgc). Only FAIL
# rows fail the run.
#
# Notes on the configurations:
#   - Workstation and server GC are separate rows, each with background GC off and on.
#   - Background GC is honoured with GCArenaScopes on: scopes stand aside while a background
#     GC runs (enters are inert, open scopes fold at its start). The arena projects set
#     gcConcurrent=0 themselves; the bgc1 rows override it, so every project also runs with
#     background GC on.
#   - Checked rows run again with DOTNET_HeapVerify=1.
#   - The store catalogue runs its two directions separately and runs the outside direction
#     with DOTNET_UseGCWriteBarrierCopy=0. With the copy off no scope opens (by design), so
#     that row proves inertness, not escape tracking; ArenaBarrierCopyOff is the regression.
#   - ArenaFoldPinned, ArenaFoldPressure and ArenaRegionDemand start their own children in
#     both GC modes; the outer row's GC mode only reaches their children through the
#     environment, and their own .csproj / arguments decide the children they run.
#   - The repository baselines are recorded at upstream 6d574553e55 with --record-baseline,
#     using the same trees and the same Checked root. A tree row regresses when a test that
#     passed in the baseline does not pass here.
set -uo pipefail
unset ARENA_LOCK_HELD

die() { printf 'acceptance: %s\n' "$*" >&2; exit 2; }

SELF_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
TESTS_DIR=$(cd -- "$SELF_DIR/.." && pwd)
REPO=$(cd -- "$SELF_DIR/../../../../.." && pwd)

LOCK=${ARENA_LOCK:-}
DOTNET_DIR=${ARENA_DOTNET_DIR:-$REPO/.dotnet}
export PATH="$DOTNET_DIR:$PATH"

COMMIT=""
RELEASE_ROOT=""
CHECKED_ROOT=""
WORK=""
BASELINE_GC=""
BASELINE_JIT=""
STRESS_ROUNDS=3
DRY=0
RECORD_BASELINE=0
TREES=1
TESTS_ROOT=""
ONLY=""
JOBS=1

while [ $# -gt 0 ]; do
    case "$1" in
        --commit) COMMIT=${2:?--commit needs a value}; shift 2 ;;
        --release-root) RELEASE_ROOT=${2:?--release-root needs a value}; shift 2 ;;
        --checked-root) CHECKED_ROOT=${2:?--checked-root needs a value}; shift 2 ;;
        --work) WORK=${2:?--work needs a value}; shift 2 ;;
        --baseline-gc) BASELINE_GC=${2:?--baseline-gc needs a value}; shift 2 ;;
        --baseline-jit) BASELINE_JIT=${2:?--baseline-jit needs a value}; shift 2 ;;
        --stress-rounds) STRESS_ROUNDS=${2:?--stress-rounds needs a value}; shift 2 ;;
        --record-baseline) RECORD_BASELINE=1; shift ;;
        --no-trees) TREES=0; shift ;;
        --tests-root) TESTS_ROOT=${2:?--tests-root needs a value}; shift 2 ;;
        --only) ONLY=${2:?--only needs a value}; shift 2 ;;
        --jobs) JOBS=${2:?--jobs needs a value}; shift 2 ;;
        --dry-run) DRY=1; shift ;;
        -h|--help) sed -n '2,48p' "$0"; exit 0 ;;
        *) die "unknown argument: $1" ;;
    esac
done

[ -n "$COMMIT" ] || die "--commit is required"
[ -n "$RELEASE_ROOT" ] || die "--release-root is required"
[ -n "$CHECKED_ROOT" ] || die "--checked-root is required"
[[ "$STRESS_ROUNDS" =~ ^[0-9]+$ ]] || die "--stress-rounds must be a number"
[[ "$JOBS" =~ ^[1-9][0-9]*$ ]] || die "--jobs must be a number, 1 or more"

SHA=$(git -C "$REPO" rev-parse --short=11 "$COMMIT" 2>/dev/null) || die "not a commit in $REPO: $COMMIT"
[ -n "$WORK" ] || WORK="$REPO/artifacts/arena/acceptance/$SHA${ONLY:+-only}"
[ -n "$BASELINE_GC" ] || BASELINE_GC="$WORK/baseline/gc.tsv"
[ -n "$BASELINE_JIT" ] || BASELINE_JIT="$WORK/baseline/jit.tsv"
RESULTS="$WORK/results.tsv"
LOG_DIR="$WORK/logs"
OUT_DIR="$WORK/out"
TREE_DIR="$WORK/tree"

if [ "$DRY" = 0 ]; then
    [ -d "$RELEASE_ROOT" ] || die "Release root not found: $RELEASE_ROOT"
    [ -d "$CHECKED_ROOT" ] || die "Checked root not found: $CHECKED_ROOT"
    [ -n "$LOCK" ] && [ -x "$LOCK" ] || die "set ARENA_LOCK to the machine lock script (with-build-lock.sh); got: ${LOCK:-unset}"
    mkdir -p "$LOG_DIR" "$OUT_DIR" "$TREE_DIR" "$(dirname "$BASELINE_GC")" "$(dirname "$BASELINE_JIT")"
    if [ "$JOBS" -gt 1 ]; then
        printf 'row\texit\texpected\tverdict\tnote\tlast line (made with --jobs %s: pass/fail rows up to %s at once, timing-dependent rows alone)\n' "$JOBS" "$JOBS" > "$RESULTS"
        ROWS_DIR="$WORK/rows"
        rm -rf "$ROWS_DIR"; mkdir -p "$ROWS_DIR"
    else
        printf 'row\texit\texpected\tverdict\tnote\tlast line\n' > "$RESULTS"
    fi
fi

# The caller's DOTNET_/COMPlus_ settings must not leak into any row.
UNSET=()
while IFS='=' read -r k _; do
    case "$k" in DOTNET_*|COMPlus_*) UNSET+=(-u "$k") ;; esac
done < <(env)

q() {
    local out="" a
    for a in "$@"; do printf -v a '%q' "$a"; out+="$a "; done
    printf '%s' "${out% }"
}

# --only: whether a row runs. Compile rows always do.
selected() { # id
    [ -z "$ONLY" ] && return 0
    case "$1" in compile\ *) return 0 ;; esac
    printf '%s\n' "$1" | grep -E -q -- "$ONLY"
}

# A row whose command does not exit as expected is FAIL, unless a fifth argument names a function that
# reads the row's log and says the row is not applicable: it prints the reason and returns 0. The verdict
# is then N/A and the reason goes into the note. Such a function must find its evidence in the log of this
# very run; a row is never not applicable by name alone.
# Runs one row's command under the machine lock (flag: nothing for alone, --shared or --shared-long) and
# writes its table line to the given file and its console line to stdout.
row_exec() { # out-file lock-flag id expected note command-string not-applicable-function log-suffix
    local out=$1 flag=$2 id=$3 exp=$4 note=$5 cmd=$6 na=$7 suffix=$8 why
    local safe log rc verdict last
    safe=$(printf '%s' "$id" | tr -c 'A-Za-z0-9_.-' '_')
    log="$LOG_DIR/$safe$suffix.log"
    # Machine load before and after the row (once the lock is held: the command's first and last line),
    # next to the log: a timed figure from a run that started loaded is flagged, not trusted.
    local loadcmd='printf "load %s runnable %s\\n" "$(cut -d" " -f1-3 /proc/loadavg)" "$(grep -c "^R" <(ps -eo stat --no-headers))"'
    # shellcheck disable=SC2086
    ( cd "$REPO" && "$LOCK" $flag bash -c "{ $loadcmd; } >> '$log.load'; $cmd; rc=\$?; { $loadcmd; } >> '$log.load'; exit \$rc" ) > "$log" 2>&1
    rc=$?
    last=$(tail -n 1 "$log" 2>/dev/null | tr '\t\r' '  ' | cut -c1-180)
    if [ "$rc" -eq "$exp" ]; then
        verdict=PASS
    elif [ -n "$na" ] && why=$("$na" "$log" "$rc"); then
        verdict=N/A
        note="NOT APPLICABLE: $why; $note"
    else
        verdict=FAIL
    fi
    printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$id" "$rc" "$exp" "$verdict" "$note" "$last" >> "$out"
    printf '%-8s %-52s exit=%-3s expected=%-3s %s\n' "$verdict" "$id" "$rc" "$exp" "$note"
    [ "$verdict" != FAIL ]
}

# --jobs N: the rows are queued as the script meets them and run at the end (run_queue). Each has a
# class: compile (shared, all before anything else), build (alone, before the trees), tree (shared-long,
# one at a time, with its comparison right after it), alone (the timing-dependent rows) and shared.
declare -a Q_ID Q_EXP Q_NOTE Q_CMD Q_NA Q_CLASS Q_COMPARE
QN=0

row_class() { # id
    case "$1" in
        compile\ *) printf compile ;;
        build\ *) printf build ;;
        tree\ run\ *) printf tree ;;
        ArenaFoldPressure\ *|ArenaRouting\ *|ArenaCloseCheck\ *|ArenaBgc*|ArenaHeapCount\ *|ArenaCollectionFolds\ *|\
        ArenaEnterQuantum\ *|ArenaRegionDemand\ *|stress\ round\ *) printf alone ;;
        *) printf shared ;;
    esac
}

row() { # id expected note command-string [not-applicable-function]
    local id=$1 exp=$2 note=$3 cmd=$4 na=${5:-}
    selected "$id" || return 0
    if [ "$DRY" = 1 ]; then
        if [ "$JOBS" -gt 1 ]; then
            printf 'DRY  %-52s expected=%-3s [%s] :: %s bash -c %s\n' "$id" "$exp" "$(row_class "$id")" "$LOCK" "$(q "$cmd")"
        else
            printf 'DRY  %-52s expected=%-3s :: %s bash -c %s\n' "$id" "$exp" "$LOCK" "$(q "$cmd")"
        fi
        return 0
    fi
    if [ "$JOBS" -gt 1 ]; then
        Q_ID[QN]=$id; Q_EXP[QN]=$exp; Q_NOTE[QN]=$note; Q_CMD[QN]=$cmd; Q_NA[QN]=$na; Q_CLASS[QN]=$(row_class "$id"); Q_COMPARE[QN]=""
        QN=$((QN + 1))
        return 0
    fi
    row_exec "$RESULTS" "" "$id" "$exp" "$note" "$cmd" "$na" "" || true
}

row_file() { printf '%s/%05d%s.tsv' "$ROWS_DIR" "$1" "${2:-}"; }

# One queued row; a shared row that fails is noted for a run alone.
run_queued() { # index lock-flag
    local i=$1 flag=$2
    if ! row_exec "$(row_file "$i")" "$flag" "${Q_ID[i]}" "${Q_EXP[i]}" "${Q_NOTE[i]}" "${Q_CMD[i]}" "${Q_NA[i]}" ""; then
        [ "$flag" = --shared ] && : > "$ROWS_DIR/$i.rerun"
    fi
    return 0
}

# Runs the queued rows of one class, up to `limit` at a time.
run_class() { # class lock-flag limit
    local class=$1 flag=$2 limit=$3 i running=0
    for ((i = 0; i < QN; i++)); do
        [ "${Q_CLASS[i]}" = "$class" ] || continue
        if [ "$limit" -le 1 ]; then
            run_queued "$i" "$flag"
            continue
        fi
        while [ "$running" -ge "$limit" ]; do wait -n || true; running=$((running - 1)); done
        run_queued "$i" "$flag" &
        running=$((running + 1))
    done
    wait
}

# The tree runs of one tree (GC or JIT), one after another, each followed by its comparison. The GC and
# JIT tree runs go alongside each other: the subtrees are disjoint, and two configurations of one tree
# never run at once.
run_trees() { # tree
    local i
    for ((i = 0; i < QN; i++)); do
        [ "${Q_CLASS[i]}" = tree ] || continue
        case "${Q_ID[i]}" in "tree run ${1,,}-"*) ;; *) continue ;; esac
        run_queued "$i" --shared-long
        if [ -n "${Q_COMPARE[i]}" ]; then
            # shellcheck disable=SC2086
            compare_tree_now "$(row_file "$i" c)" ${Q_COMPARE[i]}
        fi
    done
}

run_queue() {
    local i shared_limit=$JOBS trees=0
    run_class compile --shared "$JOBS"
    run_class build "" 1
    for ((i = 0; i < QN; i++)); do [ "${Q_CLASS[i]}" = tree ] && trees=1; done
    if [ "$trees" = 1 ]; then
        run_trees GC &
        run_trees JIT &
        # Both tree sequences count against the N slots.
        shared_limit=$((JOBS - 2))
        [ "$shared_limit" -ge 1 ] || shared_limit=1
    fi
    run_class shared --shared "$shared_limit"
    wait
    # Alone: the timing-dependent rows, then one more run of every shared row that failed.
    run_class alone "" 1
    for ((i = 0; i < QN; i++)); do
        [ -e "$ROWS_DIR/$i.rerun" ] || continue
        row_exec "$(row_file "$i" r)" "" "${Q_ID[i]} (again, alone)" "${Q_EXP[i]}" \
            "run once more alone, because it failed among $JOBS shared rows; ${Q_NOTE[i]}" "${Q_CMD[i]}" "${Q_NA[i]}" ".alone" || true
    done
    # The table, in the order the rows were met.
    cat "$ROWS_DIR"/*.tsv >> "$RESULTS" 2>/dev/null
}

# ArenaFullGcNotify and ArenaFullGcNotifyServer with background GC on. The test starts two children, one
# with scopes on and one with scopes off (its control), and both wait for the full-GC approach
# notification. Stock .NET does not support that notification with concurrent GC (the API's own error
# text, InvalidOperation_NotWithConcurrentGC: "This API is not available when the concurrent GC is
# enabled."; this runtime does not refuse the registration, it just does not deliver reliably), so with
# gcConcurrent=1 the control does not get it. The row is not applicable only when this run's log shows
# exactly that: the scopes-off control timed out waiting, the scopes-on child either timed out the same
# way or got the notification, and nothing else failed (no other FAIL line, no assert, no fatal error).
na_notify_bgc() { # log exit-code
    local log=$1 on_timeout on_ok off timeouts other
    [ "$2" -eq 1 ] || return 1
    off=$(grep -a -c '^STAT child active=0 status=Timeout ' "$log")
    on_timeout=$(grep -a -c '^STAT child active=1 status=Timeout ' "$log")
    on_ok=$(grep -a -c '^STAT child active=1 status=Succeeded ' "$log")
    [ "$off" -eq 1 ] && [ $((on_timeout + on_ok)) -eq 1 ] || return 1
    timeouts=$(grep -a -c '^FAIL: no full-GC approach notification inside the measured loop$' "$log")
    [ "$timeouts" -eq $((off + on_timeout)) ] || return 1
    other=$(grep -a '^FAIL' "$log" | grep -a -v -c -e '^FAIL: no full-GC approach notification inside the measured loop$' \
                                                    -e '^FAIL: a child did not reach the notification; ')
    [ "$other" -eq 0 ] || return 1
    ! grep -a -q -e 'ASSERT FAILED' -e 'Fatal error' -e 'ARENA .*FATAL' "$log" || return 1
    printf 'full-GC notification is not supported with concurrent GC in stock .NET; in this run the scopes-off control child timed out waiting for it'
    if [ "$on_timeout" -eq 1 ]; then printf ', exactly as the scopes-on child did'; else printf ' (the scopes-on child got it)'; fi
}

# ---- test programs -----------------------------------------------------------------------------

declare -A SRC ENVS ARGS UNSAFE EXTRA_SRC FEATURES DEFINES DLL
PROJECTS=()
for f in "$TESTS_DIR"/Arena*.csproj; do
    name=$(basename "$f" .csproj)
    PROJECTS+=("$name")
    SRC[$name]=$(sed -n 's|.*<Compile Include="\([^"]*\)".*|\1|p' "$f" | head -1)
    ENVS[$name]=$(sed -n 's|.*<CLRTestEnvironmentVariable Include="\([^"]*\)" Value="\([^"]*\)".*|\1=\2|p' "$f")
    ARGS[$name]=$(sed -n 's|.*<CLRTestExecutionArguments>\(.*\)</CLRTestExecutionArguments>.*|\1|p' "$f" | head -1)
    if grep -q '<AllowUnsafeBlocks>true' "$f"; then UNSAFE[$name]=1; else UNSAFE[$name]=0; fi
    # Further sources, compiler features and defines of the project (the $(...) parts are MSBuild's).
    EXTRA_SRC[$name]=$(sed -n 's|.*<Compile Include="\([^"]*\)".*|\1|p' "$f" | tail -n +2)
    FEATURES[$name]=$(sed -n 's|.*<Features>\(.*\)</Features>.*|\1|p' "$f" | tr ';' '\n' | grep -v '^\$(' | sed '/^$/d')
    DEFINES[$name]=$(sed -n 's|.*<DefineConstants>\(.*\)</DefineConstants>.*|\1|p' "$f" | tr ';' '\n' | grep -v '^\$(' | sed '/^$/d')
    # Programs shared by several projects compile once, under the source's name; a project with
    # features or defines of its own compiles under its own name.
    if [ -n "${FEATURES[$name]}${DEFINES[$name]}" ]; then DLL[$name]=$name; else DLL[$name]=$(basename "${SRC[$name]}" .cs); fi
done
[ "${#PROJECTS[@]}" -gt 0 ] || die "no arena test projects under $TESTS_DIR"

CSC=$(ls "$DOTNET_DIR"/sdk/*/Roslyn/bincore/csc.dll 2>/dev/null | head -1 || true)
[ -n "$CSC" ] || CSC="$DOTNET_DIR/sdk/<version>/Roslyn/bincore/csc.dll"

refs() {
    local r
    for r in "$RELEASE_ROOT"/System.*.dll "$RELEASE_ROOT/System.Private.CoreLib.dll"; do
        [ -f "$r" ] && printf -- '-r:%s\n' "$r"
    done | sort -u
}

compile_one() { # project
    local p=$1 source=${SRC[$1]} out x
    out="$OUT_DIR/${DLL[$p]}.dll"
    local -a args=("$DOTNET_DIR/dotnet" "$CSC" -nologo -nostdlib -noconfig -o+ -langversion:latest)
    [ "${UNSAFE[$p]}" = 1 ] && args+=(-unsafe)
    while IFS= read -r x; do [ -z "$x" ] || args+=("-features:$x"); done <<< "${FEATURES[$p]}"
    while IFS= read -r x; do [ -z "$x" ] || args+=("-define:$x"); done <<< "${DEFINES[$p]}"
    local r
    while IFS= read -r r; do args+=("$r"); done < <(refs)
    args+=(-out:"$out" "$TESTS_DIR/$source")
    while IFS= read -r x; do [ -z "$x" ] || args+=("$TESTS_DIR/$x"); done <<< "${EXTRA_SRC[$p]}"
    local cmd
    cmd="$(q "${UNSET[@]}") $(q "${args[@]}")"
    row "compile ${DLL[$p]}.dll" 0 "csc, Release root references" "$cmd"
}

declare -A COMPILED
for p in "${PROJECTS[@]}"; do
    source=${SRC[$p]}
    if [ -n "$source" ] && [ -z "${COMPILED[${DLL[$p]}]:-}" ]; then
        COMPILED[${DLL[$p]}]=1
        compile_one "$p"
    fi
done

PROJ_ENV=()
EXTRA_ENV=()
# Seconds a run may take. The ownership tests are short and their failure mode could be a wait, so a hang
# must not hold the machine lock for long (they bound their own waits at 20 s).
RUN_TIMEOUT=2400
short_timeout() { case "$1" in ArenaOwnership*|ArenaAbandonedScope*) printf 300 ;; *) printf 2400 ;; esac; }

arena_cmd() { # root mode dll [args...]
    local root=$1 mode=$2 dll=$3; shift 3
    local -a envargs=("${UNSET[@]}" "${PROJ_ENV[@]}")
    case "$mode" in
        wks-bgc0) envargs+=(DOTNET_gcServer=0 DOTNET_gcConcurrent=0) ;;
        wks-bgc1) envargs+=(DOTNET_gcServer=0 DOTNET_gcConcurrent=1) ;;
        svr-bgc0) envargs+=(DOTNET_gcServer=1 DOTNET_gcConcurrent=0) ;;
        svr-bgc1) envargs+=(DOTNET_gcServer=1 DOTNET_gcConcurrent=1) ;;
        *) die "bad GC mode: $mode" ;;
    esac
    envargs+=("${EXTRA_ENV[@]}" DOTNET_DbgEnableMiniDump=0)
    local -a args
    args=("env" "${envargs[@]}" timeout "$RUN_TIMEOUT" "$root/corerun" "$dll" "$@")
    q "${args[@]}"
}

root_of() { if [ "$1" = Release ]; then printf '%s' "$RELEASE_ROOT"; else printf '%s' "$CHECKED_ROOT"; fi; }

bgc_note() {
    case "$1" in
        *bgc1) printf 'background GC on (gcConcurrent=1 over the project setting)' ;;
        *) printf '' ;;
    esac
}

# Campaign trimming (owner-approved, 12 Dec; from three independent reviews):
#
# - Projects that differ from their base project only in DOTNET_gcServer run no rows: with the outer GC
#   mode over the project's own, their rows were the base project's rows again (same DLL, same final
#   environment). The project files stay for the repository tree.
SAME_AS_BASE=" ArenaAbandonedScopeServer ArenaFoldAtGcServer ArenaResetBudgetServer ArenaResetBudgetHighLoadServer "
# - Projects whose work runs in child processes that set their own GC mode: the outer mode never reaches
#   the work, so one row per build and heap verification (Release, Checked, Checked hv) instead of one per
#   outer GC mode. None of them ever ran a background-GC child; background GC is covered by ArenaRouting,
#   ArenaCloseCheck and the ArenaBgc projects. ArenaRegionDemand's children are server GC only.
#   ArenaFoldPressure's oracle child runs about 36 to 45 s in Checked, not --seconds 20: its workers check
#   the deadline once every 64 iterations (see the test).
OWN_MODE=" ArenaFoldPressure ArenaRegionDemand ArenaFoldPinned "
# - ArenaBgcServer sets DOTNET_GCHeapCount, which only server GC reads: no workstation rows.
# - Full-GC notification with background GC on is not applicable (na_notify_bgc): one such row per project
#   and GC mode (Release), not one per build and heap verification as well.

for p in "${PROJECTS[@]}"; do
    source=${SRC[$p]}
    [ -n "$source" ] || continue
    case "$SAME_AS_BASE" in *" $p "*) continue ;; esac
    dll="$OUT_DIR/${DLL[$p]}.dll"
    mapfile -t PROJ_ENV < <(printf '%s\n' "${ENVS[$p]}" | sed '/^$/d')
    TEST_ARGS=()
    if [ -n "${ARGS[$p]}" ]; then read -r -a TEST_ARGS <<< "${ARGS[$p]}"; fi
    RUN_TIMEOUT=$(short_timeout "$p")
    case "$OWN_MODE" in
        *" $p "*)
            # The outer mode is neutral (background GC off); the children choose theirs.
            if [ "$p" = ArenaRegionDemand ]; then mode=svr-bgc0; label="server GC children only"; tag=" svr"; else mode=wks-bgc0; label="children in both GC modes"; tag=""; fi
            note="${p} csproj environment and arguments; its children set their own GC mode ($label)"
            row "$p Release$tag" 100 "$note" "$(arena_cmd "$RELEASE_ROOT" "$mode" "$dll" "${TEST_ARGS[@]}")"
            row "$p Checked$tag" 100 "$note" "$(arena_cmd "$CHECKED_ROOT" "$mode" "$dll" "${TEST_ARGS[@]}")"
            EXTRA_ENV=(DOTNET_HeapVerify=1)
            row "$p Checked$tag hv" 100 "DOTNET_HeapVerify=1; $note" "$(arena_cmd "$CHECKED_ROOT" "$mode" "$dll" "${TEST_ARGS[@]}")"
            EXTRA_ENV=()
            continue
            ;;
    esac
    for root in Release Checked; do
        r=$(root_of "$root")
        for mode in wks-bgc0 wks-bgc1 svr-bgc0 svr-bgc1; do
            # A project that sets gcConcurrent=1 itself is a background GC test: it has no bgc0 rows.
            if [ "${mode##*-}" = bgc0 ] && printf '%s\n' "${ENVS[$p]}" | grep -qx 'DOTNET_gcConcurrent=1'; then
                continue
            fi
            if [ "$p" = ArenaBgcServer ] && [ "${mode%%-*}" = wks ]; then
                continue
            fi
            if [[ "$p" == ArenaFullGcNotify* ]] && [ "${mode##*-}" = bgc1 ] && [ "$root" = Checked ]; then
                continue
            fi
            note=$(bgc_note "$mode")
            EXTRA_ENV=()
            if [ "$p" = ArenaHeapCount ] && [ "${mode%%-*}" = wks ]; then
                row "$p $root $mode" 1 "server-only: refuses to run under workstation GC" \
                    "$(arena_cmd "$r" "$mode" "$dll" "${TEST_ARGS[@]}")"
                continue
            fi
            [ -z "$note" ] || note="$note; "
            note="${note}${p} csproj environment and arguments"
            if [ "$p" = ArenaPlumbingConservative ] && [ "$root" = Checked ] && [ "${mode%%-*}" = svr ]; then
                note="$note; may fail on the stock conservative GC under Checked server GC, as the base runtime does"
            fi
            na=
            case "$p $mode" in
                ArenaFullGcNotify*bgc1) na=na_notify_bgc ;;
            esac
            row "$p $root $mode" 100 "$note" "$(arena_cmd "$r" "$mode" "$dll" "${TEST_ARGS[@]}")" "$na"
            if [ "$root" = Checked ]; then
                EXTRA_ENV=(DOTNET_HeapVerify=1)
                row "$p $root $mode hv" 100 "DOTNET_HeapVerify=1; ${note}" \
                    "$(arena_cmd "$r" "$mode" "$dll" "${TEST_ARGS[@]}")" "$na"
                EXTRA_ENV=()
            fi
        done
    done
done

RUN_TIMEOUT=2400

# ---- store catalogue: every direction, and the outside direction with the copy off ---------------

p=ArenaStores
dll="$OUT_DIR/ArenaStores.dll"
mapfile -t PROJ_ENV < <(printf '%s\n' "${ENVS[$p]}" | sed '/^$/d')
for root in Release Checked; do
    r=$(root_of "$root")
    for mode in wks-bgc0 svr-bgc0; do
        for dir in young outside; do
            EXTRA_ENV=()
            row "stores $dir $root $mode" 100 "catalogue direction: $dir" \
                "$(arena_cmd "$r" "$mode" "$dll" --dir "$dir")"
        done
        EXTRA_ENV=(DOTNET_UseGCWriteBarrierCopy=0)
        row "stores outside copy=0 $root $mode" 100 \
            "copy off: no scope opens, catalogue reads back intact (inert by design)" \
            "$(arena_cmd "$r" "$mode" "$dll" --dir outside)"
        EXTRA_ENV=()
    done
done

# ---- stress loop: stated length ---------------------------------------------------------------
#
# These rounds assert safety only. With GCStress=0xC a collection can run at any instruction of compiled
# code, and every collection folds the open scope if it holds objects. So how many scopes reset, how many
# fold, and whether the wrong-hint bound pauses a thread (more than 2 folds in a thread's last 16 closes
# make its next 1,024 enters inert) say nothing about the feature there: the bound pauses as a matter of
# course. With --stress the three programs therefore do not require a scope to open or to reset and do
# not limit counter 74. What they still require, and what exit 100 means in these rows:
#   - no fatal error, assert or crash (the row's exit code);
#   - the close oracle is clean: no miss (counters 52 and 53), no escaping scope reset;
#   - every content check: checksums, and every object stored outside a scope read back intact;
#   - an enter that did not open was made inert by the bound or by a background GC, as the GC itself
#     reports per thread (ArenaEscape), and every scope that opened closed (ArenaReuse).
# Each program prints a "STRESS:" line with the counters (74, 85, opened, reset, folded by a GC), which
# is the row's last-but-one line and is kept in its log.

for i in $(seq 1 "$STRESS_ROUNDS"); do
    for t in ArenaReuse ArenaEscape ArenaCloseCheck; do
        mapfile -t PROJ_ENV < <(printf '%s\n' "${ENVS[$t]}" | sed '/^$/d')
        EXTRA_ENV=(DOTNET_GCStress=0xC)
        row "stress round $i $t" 100 "GCStress=0xC, --stress --div 5: safety only (no fatal, oracle clean, contents intact); counters reported" \
            "$(arena_cmd "$CHECKED_ROOT" wks-bgc0 "$OUT_DIR/$t.dll" --stress --div 5)"
        EXTRA_ENV=()
    done
done

# ---- repository GC and JIT trees, against the stated baseline -----------------------------------

parse_xml() { # xml dir; prints name<TAB>result
    python3 - "$1" <<'PY'
import glob, os, sys, xml.etree.ElementTree as ET
rows = {}
for x in glob.glob(os.path.join(sys.argv[1], "**", "*.testRun.xml"), recursive=True):
    try:
        root = ET.parse(x).getroot()
    except ET.ParseError:
        continue
    for a in root.iter("assembly"):
        an = os.path.basename(a.get("name") or "")
        for t in a.iter("test"):
            n = "|".join([an, t.get("name") or "", t.get("type") or "", t.get("method") or ""])
            rows[n] = t.get("result")
for n in sorted(rows):
    print(f"{n}\t{rows[n]}")
PY
}

# Tests of the repository trees that fail on the upstream runtime itself in a configuration the baseline
# was not recorded in (the baseline is a workstation GC run). One line each: "<label pattern> <test>", and
# the upstream run that shows it. A test listed here is reported as known stock, never as a regression,
# and only under the labels its pattern matches; everywhere else it must pass as the baseline says.
#
#   GC/API/GC/GetConfigurationVariables under server GC on a Checked runtime: the stock GC asserts
#   "dynamic_heap_count_data.new_n_heaps != old_n_heaps" (dynamic_heap_count.cpp:1029, change_heap_count)
#   and the test exits 134. Shown on the upstream Checked root of 6d574553e55 (no arena code), 3 runs of 3,
#   and 3 of 3 pass there under workstation GC:
#     env DOTNET_gcServer=1 DOTNET_gcConcurrent=0 CORE_ROOT=<upstream Core_Root, Checked> \
#         bash <tests root>/GC/API/GC/GetConfigurationVariables/GetConfigurationVariables.sh
#   It fails the same way here with scopes off and on, and passes on Release roots (STRIP-NOTES (s)).
#
#   GC/API/NoGCRegion/Callback under server GC with background GC on: the test races the finalizer
#   thread that runs the no-GC region callback, and in the merged binary (after five other tests in the
#   same process) it fails about half the time on the stock runtime too, with three messages ("Test #5
#   ... mode must be set", "Test #7" and "Test #9 ... allocated memory exceeds"). A reproducer of those
#   six tests, 30 runs each, interleaved, Checked: upstream 6d574553e55 16 failures (8, 6, 2); this
#   branch with scopes off 15 (3, 6, 6), with scopes on 18 (6, 6, 6) (STRIP-NOTES (t)). Listed for the
#   server background-GC label only.
KNOWN_STOCK=(
    "gc-sv-* GC/API/GC/GetConfigurationVariables/GetConfigurationVariables.cmd"
    "gc-sv-on-bgc GC/API/NoGCRegion/Callback/Callback.dll"
)

known_stock_for() { # label; prints the tests known to fail on stock under that label
    local label=$1 e
    for e in "${KNOWN_STOCK[@]}"; do
        # shellcheck disable=SC2254
        case "$label" in ${e%% *}) printf '%s\n' "${e#* }" ;; esac
    done
}

compare_tree() { # label tree xml-dir baseline-file
    selected "tree compare $1" || return 0
    if [ "$JOBS" -gt 1 ] && [ "$DRY" = 0 ]; then
        # Queued with the tree run it follows (the row queued last).
        [ "$QN" -gt 0 ] && [ "${Q_CLASS[QN - 1]}" = tree ] || die "a tree comparison without its tree run: $1"
        Q_COMPARE[QN - 1]="$1 $2 $3 $4"
        return 0
    fi
    compare_tree_now "$RESULTS" "$@"
}

compare_tree_now() { # out-file label tree xml-dir baseline-file
    local out=$1 label=$2 tree=$3 xml=$4 base=$5 got rc summary
    got="$TREE_DIR/$label.tsv"
    if [ "$DRY" = 1 ]; then
        printf 'DRY  compare %-14s %-4s against %s\n' "$label" "$tree" "$base"
        return 0
    fi
    parse_xml "$xml" > "$got"
    if [ "$RECORD_BASELINE" = 0 ] && [ ! -s "$base" ]; then
        printf '%s\t-\t0\tFAIL\tbaseline missing: %s\t%s\n' "tree compare $label" "$base" "$(wc -l < "$got") tests in this run" >> "$out"
        printf 'FAIL     tree compare %-14s baseline missing: %s\n' "$label" "$base"
        return 0
    fi
    summary=$(python3 - "$got" "$base" "$(known_stock_for "$label")" <<'PY'
import sys
def load(p):
    d = {}
    for line in open(p):
        if "\t" in line:
            n, r = line.rstrip("\n").split("\t", 1); d[n] = r
    return d
got, base = load(sys.argv[1]), load(sys.argv[2])
common = [n for n in got if n in base]
known = set(sys.argv[3].split())
notpass = [n for n in common if base[n] == "Pass" and got[n] != "Pass"]
stock = [n for n in notpass if n.split("|")[1] in known]
regress = [n for n in notpass if n not in stock]
missing = [n for n in base if n not in got]
print("%d tests, %d pass, %d in baseline, %d regressions, %d known stock failures%s, %d baseline tests absent" % (
    len(got), sum(1 for r in got.values() if r == "Pass"), len(common), len(regress), len(stock),
    "".join(" (" + n.split("|")[1] + ")" for n in stock), len(missing)))
for n in regress[:20]:
    print("  NOT PASSING:", n.split("|")[1], got[n])
# A run that produced no test, or none the baseline knows, compares nothing: that is a failure, not a pass.
sys.exit(1 if (regress or not common) else 0)
PY
)
    rc=$?
    if [ "$RECORD_BASELINE" = 1 ]; then
        cp "$got" "$base"
        printf '%s\t0\t0\tPASS\trecorded baseline: %s\t%s\n' "baseline $label" "$base" "$summary" >> "$out"
        printf 'PASS     baseline %-14s %s\n' "$label" "$summary"
    else
        if [ "$rc" -eq 0 ]; then v=PASS; else v=FAIL; fi
        printf '%s\t%s\t0\t%s\t%s\t%s\n' "tree compare $label" "$rc" "$v" "$tree tree against $(basename "$base")" "$summary" >> "$out"
        printf '%-8s tree compare %-14s %s\n' "$v" "$label" "$summary"
    fi
}

if [ "$TREES" = 1 ]; then
    TREE_ROOT_ARG=()
    if [ -n "$TESTS_ROOT" ]; then
        [ "$DRY" = 1 ] || [ -d "$TESTS_ROOT/GC" ] || die "no GC tree under $TESTS_ROOT"
        [ "$DRY" = 1 ] || [ -d "$TESTS_ROOT/JIT" ] || die "no JIT tree under $TESTS_ROOT"
        RUNNER_ROOT="$REPO/artifacts/tests/coreclr/$(basename "$TESTS_ROOT")"
        [ "$DRY" = 1 ] || [ "$(readlink -f "$RUNNER_ROOT")" = "$(readlink -f "$TESTS_ROOT")" ] || \
            die "the test runner expects the tests in $RUNNER_ROOT; link it to $TESTS_ROOT"
        row "test trees" 0 "prebuilt GC and JIT trees: $TESTS_ROOT (no tree build in this run)" "$(q test -d "$TESTS_ROOT/GC" -a -d "$TESTS_ROOT/JIT")"
    else
        row "build GC test tree" 0 "src/tests/build.sh -tree:GC" \
            "$(q "${UNSET[@]}") $(q "$REPO/src/tests/build.sh" x64 Release -tree:GC)"
        row "build JIT test tree" 0 "src/tests/build.sh -tree:JIT" \
            "$(q "${UNSET[@]}") $(q "$REPO/src/tests/build.sh" x64 Release -tree:JIT)"
    fi

    for spec in "gc-off GC 0 0 0" "gc-on GC 0 1 0" "gc-on-bgc GC 0 1 1" "gc-sv-off GC 1 0 0" "gc-sv-on GC 1 1 0" \
                "gc-sv-on-bgc GC 1 1 1" "jit-off JIT 0 0 0" "jit-on JIT 0 1 0"; do
        set -- $spec
        label=$1 tree=$2 server=$3 scopes=$4 concurrent=$5
        out="$TREE_DIR/$label"
        mkdir -p "$out" 2>/dev/null || true
        envargs=("${UNSET[@]}" DOTNET_gcServer="$server" DOTNET_gcConcurrent="$concurrent" DOTNET_DbgEnableMiniDump=0)
        [ "$scopes" = 1 ] && envargs+=(DOTNET_GCArenaScopes=1)
        cmd=$(q env "${envargs[@]}" "$REPO/src/tests/run.sh" x64 release \
                --coreRootDir="$CHECKED_ROOT" "${TREE_ROOT_ARG[@]}" "--tree=$tree" --logsDir="$out/xml")
        row "tree run $label" 0 "repository $tree tree, scopes $([ "$scopes" = 1 ] && echo on || echo off), $([ "$server" = 1 ] && echo server || echo workstation) GC, background GC $([ "$concurrent" = 1 ] && echo on || echo off)" "$cmd"
        if [ "$tree" = GC ]; then base=$BASELINE_GC; else base=$BASELINE_JIT; fi
        compare_tree "$label" "$tree" "$out/xml" "$base"
    done
fi

if [ "$DRY" = 1 ]; then
    printf '\nDRY RUN: %d projects, stress rounds %s, trees %s; nothing executed.\n' \
        "${#PROJECTS[@]}" "$STRESS_ROUNDS" "$([ "$TREES" = 1 ] && echo on || echo off)"
    exit 0
fi

[ "$JOBS" -le 1 ] || run_queue

printf '\n== results ==\n'
[ "$JOBS" -le 1 ] || printf 'made with --jobs %s: pass/fail rows up to %s at once (shared lock), timing-dependent rows alone\n' "$JOBS" "$JOBS"
awk -F'\t' 'NR > 1 { n[$4]++ } END { printf "PASS %d  FAIL %d  N/A %d  rows %d\n", n["PASS"], n["FAIL"], n["N/A"], NR - 1 }' "$RESULTS"
awk -F'\t' 'NR > 1 && $4 == "N/A" { printf "N/A  %s: %s\n", $1, $5 }' "$RESULTS"
[ -z "$ONLY" ] || printf 'PARTIAL RUN (--only %s): not an acceptance run\n' "$ONLY"
printf 'table: %s\n' "$RESULTS"
awk -F'\t' 'NR > 1 && $4 == "FAIL" { found = 1 } END { exit found ? 1 : 0 }' "$RESULTS"
exit $?
