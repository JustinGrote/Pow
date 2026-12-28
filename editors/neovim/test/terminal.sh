#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/../../.."
mkdir -p artifacts
work="artifacts/nvim-$$"
mkdir -m 700 "$work"
trap 'rm -rf -- "$work"' EXIT

export POWERSHELL_LSP_NVIM_TEST_ROOT="$PWD/$work"
export XDG_CONFIG_HOME="$POWERSHELL_LSP_NVIM_TEST_ROOT/config"
export XDG_CACHE_HOME="$POWERSHELL_LSP_NVIM_TEST_ROOT/cache"
export XDG_DATA_HOME="$POWERSHELL_LSP_NVIM_TEST_ROOT/data"
export XDG_STATE_HOME="$POWERSHELL_LSP_NVIM_TEST_ROOT/state"
export NVIM_APPNAME=nvim
# Linux named pipes are Unix sockets with a short path limit.
if [[ -d /proc/$$/cwd ]]; then
    export TMPDIR="/proc/$$/cwd/$work/tmp"
else
    export TMPDIR="$POWERSHELL_LSP_NVIM_TEST_ROOT/tmp"
fi
mkdir -p "$TMPDIR"
nvim --headless -u NONE -i NONE -l editors/neovim/test/terminal.lua
