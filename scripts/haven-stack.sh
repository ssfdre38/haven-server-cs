#!/usr/bin/env bash
# =============================================================================
# Haven Sovereign Full-Stack AI Launcher (Linux / macOS)
# Unifies:
#   1. haven-cpp          (haven-server,      port 11436) — LLM + Vision + HMB
#   2. haven-diffusion    (haven-diff-server, port 1235)  — Diffusion + LoRA
#   3. haven-server-cs    (haven-server-cs,   port 18799) — .NET 10 Control Plane
# =============================================================================
set -euo pipefail

LLM_PORT="${HAVEN_LLM_PORT:-11436}"
DIFF_PORT="${HAVEN_DIFF_PORT:-1235}"
GW_PORT="${HAVEN_GW_PORT:-18799}"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
HMB_VAULT="${HAVEN_HMB_VAULT:-$REPO_ROOT/haven_vault.hmb}"
MODE="${1:-start}"

info() { echo -e "\033[0;36m[haven-stack]\033[0m $*"; }
ok()   { echo -e "\033[0;32m[haven-stack]\033[0m $*"; }
warn() { echo -e "\033[1;33m[haven-stack]\033[0m $*"; }

is_up() { curl -fsS --max-time 2 "$1" >/dev/null 2>&1; }

if [[ "$MODE" == "--stop" || "$MODE" == "stop" ]]; then
    info "Stopping Haven Stack daemons..."
    pkill -f "haven-server-cs" 2>/dev/null || true
    pkill -f "haven-diff-server" 2>/dev/null || true
    pkill -f "haven-server" 2>/dev/null || true
    ok "Haven Stack stopped."
    exit 0
fi

if [[ "$MODE" == "--status" || "$MODE" == "status" ]]; then
    is_up "http://127.0.0.1:$LLM_PORT/health" && ok "haven-cpp ($LLM_PORT): ONLINE" || warn "haven-cpp ($LLM_PORT): OFFLINE"
    is_up "http://127.0.0.1:$DIFF_PORT/health" && ok "haven-diffusion ($DIFF_PORT): ONLINE" || warn "haven-diffusion ($DIFF_PORT): OFFLINE"
    is_up "http://127.0.0.1:$GW_PORT/api/stack/status" && ok "haven-server-cs ($GW_PORT): ONLINE" || warn "haven-server-cs ($GW_PORT): OFFLINE"
    exit 0
fi

if is_up "http://127.0.0.1:$LLM_PORT/health"; then
    ok "haven-cpp already online at http://127.0.0.1:$LLM_PORT"
elif command -v haven-server >/dev/null 2>&1; then
    info "Starting haven-server on port $LLM_PORT (shared HMB: $HMB_VAULT)..."
    nohup haven-server --host 127.0.0.1 --port "$LLM_PORT" --hmb "$HMB_VAULT" >/tmp/haven-cpp.log 2>&1 &
else
    warn "haven-server binary not found in PATH."
fi

if is_up "http://127.0.0.1:$DIFF_PORT/health"; then
    ok "haven-diffusion already online at http://127.0.0.1:$DIFF_PORT"
elif command -v haven-diff-server >/dev/null 2>&1; then
    info "Starting haven-diff-server on port $DIFF_PORT..."
    nohup haven-diff-server --host 127.0.0.1 --port "$DIFF_PORT" --hmb "$HMB_VAULT" >/tmp/haven-diffusion.log 2>&1 &
else
    warn "haven-diff-server binary not found in PATH."
fi

if is_up "http://127.0.0.1:$GW_PORT/api/stack/status"; then
    ok "haven-server-cs already online at http://127.0.0.1:$GW_PORT"
else
    CS_BIN=""
    for c in "$REPO_ROOT/build/dist/linux-x64/haven-server-cs" "$REPO_ROOT/bin/Release/net10.0/haven-server-cs" "$(command -v haven-server-cs 2>/dev/null || true)"; do
        if [[ -n "$c" && -x "$c" ]]; then CS_BIN="$c"; break; fi
    done
    if [[ -n "$CS_BIN" ]]; then
        info "Starting haven-server-cs on port $GW_PORT..."
        (cd "$REPO_ROOT" && nohup "$CS_BIN" >/tmp/haven-server-cs.log 2>&1 &)
    else
        warn "haven-server-cs binary not found. Run ./install.sh first."
    fi
fi

sleep 2
ok "Control Plane UI   : http://127.0.0.1:$GW_PORT"
ok "Haven C++ LLM      : http://127.0.0.1:$LLM_PORT"
ok "Haven Diffusion    : http://127.0.0.1:$DIFF_PORT"
ok "Shared 64-bit HMB  : $HMB_VAULT"
