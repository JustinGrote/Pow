#!/usr/bin/env bash
set -euo pipefail

if [[ ${1:-} != --in-xvfb ]]; then
    exec xvfb-run -a bash "$0" --in-xvfb "$@"
fi
shift
package=$(realpath "${1:?Pass the built Zed package directory}")
server=$(realpath "${2:?Pass the published powershell-lsp executable}")
test -r "$package/extension.wasm"
test -r "$package/grammars/powershell.wasm"
test -x "$server"

artifacts="$(cd "$(dirname "$0")/../../.." && pwd)/artifacts"
mkdir -p "$artifacts"
temp=$(mktemp -d "$artifacts/zed-smoke.XXXXXX")
zed_pid=
cleanup() {
    if [[ -n $zed_pid ]]; then
        kill "$zed_pid" 2>/dev/null || true
        wait "$zed_pid" 2>/dev/null || true
    fi
    rm -rf -- "$temp"
}
trap cleanup EXIT

export ZED_POW_TRACE="$temp/trace"
export ZED_POW_SERVER="$server"
export PATH="$temp/bin:$PATH"
export ZED_STATELESS=1
export ZED_ALLOW_EMULATED_GPU=1
mkdir -p "$temp/bin" "$temp/trace" "$temp/workspace/.zed" "$temp/user/config" "$temp/user/extensions/installed"
cp -R "$package" "$temp/user/extensions/installed/native-powershell-lsp"

cat >"$temp/user/config/settings.json" <<'JSON'
{
  "telemetry": { "diagnostics": false, "metrics": false },
  "auto_update": false,
  "show_welcome_page": false,
  "session": { "trust_all_worktrees": true }
}
JSON
cat >"$temp/bin/powershell-lsp" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
mode="${1:-lsp}"
tee "$ZED_POW_TRACE/$mode.requests" | "$ZED_POW_SERVER" "$@" | tee "$ZED_POW_TRACE/$mode.responses"
SH
chmod u+x "$temp/bin/powershell-lsp"

printf '%s\n' "\$word = 'hello'" 'Write-Output $word' >"$temp/workspace/debug.ps1"
cat >"$temp/workspace/.zed/debug.json" <<'JSON'
[
  {
    "label": "PowerShell breakpoint smoke test",
    "adapter": "powershell-lsp",
    "request": "launch",
    "script": "$ZED_WORKTREE_ROOT/debug.ps1"
  }
]
JSON

timeout 90s zed --foreground --user-data-dir "$temp/user" \
    "$temp/workspace" "$temp/workspace/debug.ps1:2:1" >"$temp/zed.log" 2>&1 &
zed_pid=$!

wait_for_trace() {
    for ((attempt = 0; attempt < 20; attempt++)); do
        if grep -Fq -- "$1" "$ZED_POW_TRACE/$2" 2>/dev/null; then
            return 0
        fi
        sleep 1
    done
    printf 'Missing %s in %s.\n' "$1" "$2" >&2
    return 1
}

run_action() {
    xdotool key ctrl+shift+p
    sleep 1
    xdotool type "$1"
    sleep 1
    xdotool key Return
}

window=$(timeout 20s xdotool search --sync --onlyvisible --class zed | head -1)
xdotool windowfocus --sync "$window"
wait_for_trace '"textDocumentSync":2' lsp.responses
wait_for_trace '"method":"textDocument/didOpen"' lsp.requests
run_action 'editor: toggle breakpoint'
run_action 'debugger: start'
sleep 1
xdotool key Return
wait_for_trace '"event":"stopped"' dap.responses
wait_for_trace '"reason":"breakpoint"' dap.responses
wait_for_trace '"name":"word","value":"hello"' dap.responses
run_action 'debugger: continue'
wait_for_trace '"event":"terminated"' dap.responses
printf 'Zed initialized PowerShell LSP, hit a DAP breakpoint, and continued to exit.\n'
