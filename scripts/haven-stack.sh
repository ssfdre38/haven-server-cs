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
SCRIPT_PATH="${BASH_SOURCE[0]}"
while [[ -L "$SCRIPT_PATH" ]]; do
    SCRIPT_DIR="$(cd -P "$(dirname "$SCRIPT_PATH")" && pwd)"
    SCRIPT_TARGET="$(readlink "$SCRIPT_PATH")"
    if [[ "$SCRIPT_TARGET" != /* ]]; then
        SCRIPT_PATH="$SCRIPT_DIR/$SCRIPT_TARGET"
    else
        SCRIPT_PATH="$SCRIPT_TARGET"
    fi
done
REPO_ROOT="$(cd -P "$(dirname "$SCRIPT_PATH")/.." && pwd)"
if [[ -d "$REPO_ROOT/data" ]]; then
    DEFAULT_HMB="$REPO_ROOT/data/haven_vault.hmb"
else
    DEFAULT_HMB="$REPO_ROOT/haven_vault.hmb"
fi
HMB_VAULT="${HAVEN_HMB_VAULT:-$DEFAULT_HMB}"
MODE="${1:-start}"

find_bin() {
    for c in "$@"; do
        if [[ -n "$c" && -x "$c" ]]; then echo "$c"; return 0; fi
    done
    return 1
}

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

if [[ "$MODE" == "--bootstrap-models" || "$MODE" == "bootstrap" ]]; then
    mkdir -p "$HOME/HavenSuite/models/llm" "$HOME/HavenSuite/models/diffusion" "$HOME/HavenSuite/models/loras"
    info "Downloading starter Gemma 4.5 E4B Vision (5.63 GB) -> $HOME/HavenSuite/models/llm/"
    curl -fL -C - --progress-bar -o "$HOME/HavenSuite/models/llm/gemma4.5-e4b-iq4xs-mmproj.gguf" \
        "https://huggingface.co/ssfdre38/gemma4.5-turbo-gguf/resolve/main/gemma4.5-e4b-iq4xs-mmproj.gguf"
    info "Downloading starter DreamShaper 8 LCM (1.99 GB) -> $HOME/HavenSuite/models/diffusion/"
    curl -fL -C - --progress-bar -o "$HOME/HavenSuite/models/diffusion/DreamShaper8_LCM.safetensors" \
        "https://huggingface.co/haven-ai-companion/haven-sd-dreamshaper-lcm/resolve/main/DreamShaper8_LCM.safetensors"
    ok "Starter Sovereign Models downloaded! Start the stack with: haven-suite"
    exit 0
fi

mkdir -p "$HOME/HavenSuite/models/llm" "$HOME/HavenSuite/models/diffusion" "$HOME/HavenSuite/models/loras"

LLM_BIN="$(find_bin "$REPO_ROOT/bin/haven-server" "$(command -v haven-server 2>/dev/null || true)" || true)"
if is_up "http://127.0.0.1:$LLM_PORT/health"; then
    ok "haven-cpp already online at http://127.0.0.1:$LLM_PORT"
elif [[ -n "$LLM_BIN" ]]; then
    LLM_FLAGS=(--host 127.0.0.1 --port "$LLM_PORT")
    if "$LLM_BIN" --help 2>&1 | grep -q -- '--hmb'; then
        LLM_FLAGS+=(--hmb "$HMB_VAULT")
    fi
    info "Starting haven-server ($LLM_BIN) on port $LLM_PORT..."
    (cd "$(dirname "$LLM_BIN")" && nohup "$LLM_BIN" "${LLM_FLAGS[@]}" >/tmp/haven-cpp.log 2>&1 &)
else
    warn "haven-server binary not found in $REPO_ROOT/bin or PATH."
fi

DIFF_BIN="$(find_bin "$REPO_ROOT/bin/haven-diff-server" "$(command -v haven-diff-server 2>/dev/null || true)" || true)"
if is_up "http://127.0.0.1:$DIFF_PORT/health"; then
    ok "haven-diffusion already online at http://127.0.0.1:$DIFF_PORT"
elif [[ -n "$DIFF_BIN" ]]; then
    info "Starting haven-diff-server ($DIFF_BIN) on port $DIFF_PORT..."
    (cd "$(dirname "$DIFF_BIN")" && nohup "$DIFF_BIN" \
        --host 127.0.0.1 --port "$DIFF_PORT" \
        --models-dir "$HOME/HavenSuite/models/diffusion" \
        --loras-dir "$HOME/HavenSuite/models/loras" \
        --hmb "$HMB_VAULT" >/tmp/haven-diffusion.log 2>&1 &)
else
    warn "haven-diff-server binary not found in $REPO_ROOT/bin or PATH."
fi

if is_up "http://127.0.0.1:$GW_PORT/api/stack/status"; then
    ok "haven-server-cs already online at http://127.0.0.1:$GW_PORT"
else
    CS_BIN="$(find_bin "$REPO_ROOT/haven-server-cs" "$REPO_ROOT/build/dist/linux-x64/haven-server-cs" "$REPO_ROOT/bin/Release/net10.0/haven-server-cs" "$(command -v haven-server-cs 2>/dev/null || true)" || true)"
    if [[ -n "$CS_BIN" ]]; then
        info "Starting haven-server-cs ($CS_BIN) on port $GW_PORT..."
        (cd "$REPO_ROOT" && nohup "$CS_BIN" >/tmp/haven-server-cs.log 2>&1 &)
    else
        warn "haven-server-cs binary not found. Run ./installer/install-haven-suite.sh first."
    fi
fi

for _ in $(seq 1 30); do
    if is_up "http://127.0.0.1:$GW_PORT/api/stack/status"; then break; fi
    sleep 0.5
done
ok "Control Plane UI   : http://127.0.0.1:$GW_PORT  (Open 📦 Model Hub to pull weights)"
ok "Haven C++ LLM      : http://127.0.0.1:$LLM_PORT"
ok "Haven Diffusion    : http://127.0.0.1:$DIFF_PORT"
ok "Shared 64-bit HMB  : $HMB_VAULT"
