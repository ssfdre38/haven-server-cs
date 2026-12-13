#!/usr/bin/env bash
# =============================================================================
# Haven Server CS — macOS Installer
# =============================================================================
# Usage:
#   sudo bash build/macos/install.sh [binary_path]
#   sudo bash build/macos/install.sh --uninstall
#
# What this script does:
#   1. Installs the binary & assets to  /usr/local/opt/haven-server-cs/
#   2. Copies default config/assets
#   3. Creates a symlink                /usr/local/bin/haven-server-cs
#   4. Runs  haven-server-cs install-service  (writes launchd plist)
#   5. Loads the daemon
# =============================================================================
set -euo pipefail

INSTALL_DIR="/usr/local/opt/haven-server-cs"
BIN_LINK="/usr/local/bin/haven-server-cs"
SERVICE_NAME="com.haven-server-cs"
PLIST_PATH="/Library/LaunchDaemons/${SERVICE_NAME}.plist"

RED='\033[0;31m'; GREEN='\033[0;32m'; CYAN='\033[0;36m'; YELLOW='\033[1;33m'; NC='\033[0m'
info()  { echo -e "${CYAN}[haven-server-cs]${NC} $*"; }
ok()    { echo -e "${GREEN}[haven-server-cs]${NC} $*"; }
warn()  { echo -e "${YELLOW}[haven-server-cs]${NC} $*"; }
die()   { echo -e "${RED}[error]${NC} $*" >&2; exit 1; }

# ── Root check ────────────────────────────────────────────────────────────────
[[ $EUID -eq 0 ]] || die "Run as root: sudo bash $0"

# ── Uninstall mode ────────────────────────────────────────────────────────────
if [[ "${1:-}" == "--uninstall" ]]; then
    info "Uninstalling Haven Server CS…"
    launchctl unload -w "$PLIST_PATH" 2>/dev/null || true
    if [[ -x "$INSTALL_DIR/haven-server-cs" ]]; then
        "$INSTALL_DIR/haven-server-cs" uninstall-service 2>/dev/null || true
    fi
    rm -f "$BIN_LINK"
    echo ""
    echo "Files preserved at $INSTALL_DIR (database, config)."
    echo "Remove manually:  sudo rm -rf $INSTALL_DIR"
    ok "Daemon removed."
    exit 0
fi

# ── Locate binary ─────────────────────────────────────────────────────────────
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# Auto-detect source directory (where assets and binary reside)
SRC_DIR="$SCRIPT_DIR"
if [[ -d "$SCRIPT_DIR/../../wwwroot" ]]; then
    SRC_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
elif [[ -d "$SCRIPT_DIR/../wwwroot" ]]; then
    SRC_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
fi

BINARY="${1:-$SRC_DIR/haven-server-cs}"
[[ -f "$BINARY" ]] || die "Binary not found: $BINARY\nUsage: sudo bash $0 /path/to/haven-server-cs"
BIN_DIR="$(cd "$(dirname "$BINARY")" && pwd)"

info "Installing Haven Server CS from: $BINARY"

# ── Check for SQLite3 ─────────────────────────────────────────────────────────
if ! command -v sqlite3 &>/dev/null; then
    info "SQLite3 not found. Installing it via Homebrew…"
    if command -v brew &>/dev/null; then
        if [[ -n "${SUDO_USER:-}" ]]; then
            sudo -u "$SUDO_USER" brew install sqlite
        else
            brew install sqlite
        fi
    else
        warn "Could not install sqlite3 automatically (Homebrew not found). Please install the 'sqlite' package manually."
    fi
fi

# ── Install files ─────────────────────────────────────────────────────────────
info "Installing to $INSTALL_DIR…"
mkdir -p "$INSTALL_DIR"

# Binary + native dylibs (e.g., libe_sqlite3.dylib) + staticwebassets manifest
install -m 755 "$BINARY" "$INSTALL_DIR/haven-server-cs"
xattr -d com.apple.quarantine "$INSTALL_DIR/haven-server-cs" 2>/dev/null || true
for dylib in "$BIN_DIR"/*.dylib "$SRC_DIR"/*.dylib; do
    if [[ -f "$dylib" ]]; then
        install -m 755 "$dylib" "$INSTALL_DIR/$(basename "$dylib")"
        xattr -d com.apple.quarantine "$INSTALL_DIR/$(basename "$dylib")" 2>/dev/null || true
    fi
done
for manifest in "$BIN_DIR"/*.staticwebassets.endpoints.json "$SRC_DIR"/*.staticwebassets.endpoints.json; do
    if [[ -f "$manifest" ]]; then
        install -m 644 "$manifest" "$INSTALL_DIR/$(basename "$manifest")"
    fi
done

# appsettings.json.example (only if not already present)
if [[ -f "$SRC_DIR/appsettings.json.example" && ! -f "$INSTALL_DIR/appsettings.json.example" ]]; then
    install -m 644 "$SRC_DIR/appsettings.json.example" "$INSTALL_DIR/appsettings.json.example"
fi

# wwwroot (static web UI)
if [[ -d "$SRC_DIR/wwwroot" ]]; then
    cp -r "$SRC_DIR/wwwroot" "$INSTALL_DIR/"
fi

# personality (default starter files — don't overwrite customised files)
if [[ -d "$SRC_DIR/personality" ]]; then
    mkdir -p "$INSTALL_DIR/personality"
    cp -rn "$SRC_DIR/personality/." "$INSTALL_DIR/personality/" 2>/dev/null || true
fi

# plugins (bundled plugin manifests — never copy C# source files)
if [[ -d "$BIN_DIR/plugins" ]]; then
    mkdir -p "$INSTALL_DIR/plugins"
    cp -r "$BIN_DIR/plugins/." "$INSTALL_DIR/plugins/"
elif [[ -d "$SRC_DIR/plugins" ]]; then
    mkdir -p "$INSTALL_DIR/plugins"
    cp -r "$SRC_DIR/plugins/." "$INSTALL_DIR/plugins/"
elif [[ -d "$SRC_DIR/Plugins" ]]; then
    for pdir in core-tools example-http; do
        if [[ -f "$SRC_DIR/Plugins/$pdir/plugin.json" ]]; then
            mkdir -p "$INSTALL_DIR/plugins/$pdir"
            install -m 644 "$SRC_DIR/Plugins/$pdir/plugin.json" "$INSTALL_DIR/plugins/$pdir/plugin.json"
        fi
    done
fi

# WhatsApp QR bridge source files (exclude auth_state and node_modules)
WA_SRC=""
if [[ -d "$BIN_DIR/scripts/whatsapp-bridge" ]]; then
    WA_SRC="$BIN_DIR/scripts/whatsapp-bridge"
elif [[ -d "$SRC_DIR/scripts/whatsapp-bridge" ]]; then
    WA_SRC="$SRC_DIR/scripts/whatsapp-bridge"
fi
if [[ -n "$WA_SRC" ]]; then
    mkdir -p "$INSTALL_DIR/scripts/whatsapp-bridge"
    for wf in index.js package.json README.md; do
        if [[ -f "$WA_SRC/$wf" ]]; then
            install -m 644 "$WA_SRC/$wf" "$INSTALL_DIR/scripts/whatsapp-bridge/$wf"
        fi
    done
fi

# Symlink so 'haven-server-cs' works anywhere in the terminal
ln -sf "$INSTALL_DIR/haven-server-cs" "$BIN_LINK"

# ── Register and start daemon ─────────────────────────────────────────────────
info "Registering launchd daemon…"
"$INSTALL_DIR/haven-server-cs" install-service

ok "Haven Server CS installed and running."
echo ""
echo "  Web UI:    http://localhost:18799"
echo "  Admin:     http://localhost:18799/admin.html"
echo "  Logs:      tail -f /var/log/haven-server-cs/stdout.log"
echo "  Config:    $INSTALL_DIR/config.json"
echo "  Stop:      sudo launchctl stop $SERVICE_NAME"
echo "  Remove:    sudo bash $0 --uninstall"
echo ""

# ── Check for Tailscale Mesh VPN ──────────────────────────────────────────────
if [[ -t 0 ]] && ! command -v tailscale &>/dev/null; then
    echo ""
    warn "For secure remote access without port-forwarding, we highly recommend Tailscale."
    read -p "Would you like to install Tailscale securely now? (y/n): " -r response
    if [[ "$response" =~ ^[Yy]$ ]]; then
        info "Installing Tailscale..."
        if command -v brew &>/dev/null; then
            if [[ -n "${SUDO_USER:-}" ]]; then
                sudo -u "$SUDO_USER" brew install tailscale
            else
                brew install tailscale
            fi
            ok "Tailscale installed! Run 'tailscale up' to join your secure tailnet."
        else
            warn "Homebrew not found. Please install Tailscale manually from: https://tailscale.com"
        fi
    fi
fi
