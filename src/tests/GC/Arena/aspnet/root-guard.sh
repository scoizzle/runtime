# Guards for dotnet roots (sourced by verify-flow.sh and the probe scripts).
# A root must be a real directory outside the shared SDK: overlaying a test
# runtime into a link that resolves into the SDK replaces the runtime every
# other build on the machine uses (and crashes the dotnet processes running).

# root_guard <path> <sdk>: fails if <path> or any directory on it up to the
# root's shared folder is a symbolic link, or if it resolves inside <sdk>.
root_guard() {
    local path="$1" sdk="$2" real p
    real=$(readlink -f "$path") || { echo "root guard: cannot resolve $path" >&2; return 1; }
    case "$real/" in
        "$sdk"/*) echo "root guard: $path resolves inside the SDK ($real)" >&2; return 1 ;;
    esac
    p="$path"
    while [ -n "$p" ] && [ "$p" != "/" ] && [ "$p" != "." ]; do
        if [ -L "$p" ]; then
            echo "root guard: $p is a symbolic link" >&2; return 1
        fi
        case "$(basename "$p")" in dotnet-*|roots) break ;; esac
        p=$(dirname "$p")
    done
    if [ -d "$path/shared" ] && [ -L "$path/shared" ]; then
        echo "root guard: $path/shared is a symbolic link" >&2; return 1
    fi
    return 0
}

# sdk_guard <sdk>: fails if the SDK's runtime is a locally built one (42.42.42).
sdk_guard() {
    local sdk="$1" f
    for f in "$sdk"/shared/Microsoft.NETCore.App/*/libcoreclr.so; do
        if strings "$f" | grep -q '42\.42\.42'; then
            echo "SDK GUARD: $f carries a locally built runtime (42.42.42): the shared SDK was overwritten" >&2
            return 1
        fi
    done
    return 0
}
