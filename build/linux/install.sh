#!/usr/bin/env bash
# =============================================================================
# Haven Server CS — Linux Installer
# =============================================================================
# Usage:
#   sudo bash build/linux/install.sh [binary_path]
#   sudo bash build/linux/install.sh --uninstall
#
# If binary_path is omitted it looks for haven-server-cs in the extracted zip
# directory alongside this script.
#
# What this script does:
#   1. Creates a dedicated system user  haven-server-cs
#   2. Installs the binary & assets to  /opt/haven-server-cs/
#   3. Symlinks                         /usr/local/bin/haven-server-cs
#   4. Runs  haven-server-cs install-service  (writes systemd unit)
#   5. Enables and starts the service
# =============================================================================
set -euo pipefail

INSTALL_DIR="/opt/haven-server-cs"
BIN_LINK="/usr/local/bin/haven-server-cs"
SERVICE_USER="haven-server-cs"
SERVICE_NAME="haven-server-cs"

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
    systemctl stop    "$SERVICE_NAME" 2>/dev/null || true
    systemctl disable "$SERVICE_NAME" 2>/dev/null || true
    if [[ -x "$INSTALL_DIR/haven-server-cs" ]]; then
        "$INSTALL_DIR/haven-server-cs" uninstall-service 2>/dev/null || true
    fi
    rm -f "$BIN_LINK"
    echo ""
    echo "Files preserved at $INSTALL_DIR (database, config)."
    echo "Remove manually:  sudo rm -rf $INSTALL_DIR"
    ok "Service removed."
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
    info "SQLite3 not found. Installing it…"
    if command -v apt-get &>/dev/null; then
        apt-get update && apt-get install -y sqlite3
    elif command -v dnf &>/dev/null; then
        dnf install -y sqlite
    elif command -v yum &>/dev/null; then
        yum install -y sqlite
    elif command -v pacman &>/dev/null; then
        pacman -S --noconfirm sqlite
    else
        warn "Could not install sqlite3 automatically. Please install the 'sqlite3' package manually."
    fi
fi

# ── Create system user ────────────────────────────────────────────────────────
if ! id "$SERVICE_USER" &>/dev/null; then
    info "Creating system user '$SERVICE_USER'…"
    useradd --system --no-create-home --shell /sbin/nologin "$SERVICE_USER"
fi

# ── Install files ─────────────────────────────────────────────────────────────
info "Installing to $INSTALL_DIR…"
mkdir -p "$INSTALL_DIR"

# Binary + native shared libs (e.g., libe_sqlite3.so) + staticwebassets manifest
install -m 755 "$BINARY" "$INSTALL_DIR/haven-server-cs"
for sofile in "$BIN_DIR"/*.so "$SRC_DIR"/*.so; do
    if [[ -f "$sofile" ]]; then
        install -m 755 "$sofile" "$INSTALL_DIR/$(basename "$sofile")"
    fi
done
for manifest in "$BIN_DIR"/*.staticwebassets.endpoints.json "$SRC_DIR"/*.staticwebassets.endpoints.json; do
    if [[ -f "$manifest" ]]; then
        install -m 644 "$manifest" "$INSTALL_DIR/$(basename "$manifest")"
    fi
done

# appsettings.json.example (only if not already present — don't overwrite user config)
if [[ -f "$SRC_DIR/appsettings.json.example" && ! -f "$INSTALL_DIR/appsettings.json.example" ]]; then
    install -m 644 "$SRC_DIR/appsettings.json.example" "$INSTALL_DIR/appsettings.json.example"
fi

# wwwroot (static web UI)
if [[ -d "$SRC_DIR/wwwroot" ]]; then
    cp -r --no-preserve=ownership "$SRC_DIR/wwwroot" "$INSTALL_DIR/"
fi

# personality (default starter files — don't overwrite customised files)
if [[ -d "$SRC_DIR/personality" ]]; then
    mkdir -p "$INSTALL_DIR/personality"
    cp -rn --no-preserve=ownership "$SRC_DIR/personality/." "$INSTALL_DIR/personality/"
fi

# plugins (bundled plugin manifests — never copy C# source files)
if [[ -d "$BIN_DIR/plugins" ]]; then
    mkdir -p "$INSTALL_DIR/plugins"
    cp -r --no-preserve=ownership "$BIN_DIR/plugins/." "$INSTALL_DIR/plugins/"
elif [[ -d "$SRC_DIR/plugins" ]]; then
    mkdir -p "$INSTALL_DIR/plugins"
    cp -r --no-preserve=ownership "$SRC_DIR/plugins/." "$INSTALL_DIR/plugins/"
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

# Fix ownership
chown -R "$SERVICE_USER:$SERVICE_USER" "$INSTALL_DIR"

# ── Register and start service ────────────────────────────────────────────────
if command -v systemctl &>/dev/null && [[ -d /run/systemd/system ]]; then
    info "Registering systemd service…"
    "$INSTALL_DIR/haven-server-cs" install-service

    info "Enabling and starting $SERVICE_NAME…"
    systemctl enable "$SERVICE_NAME"
    systemctl restart "$SERVICE_NAME"
else
    warn "systemd not active; skipping service registration. Start manually with: $INSTALL_DIR/haven-server-cs"
fi

ok "Haven Server CS installed and running."
echo ""
echo "  Web UI:   http://localhost:18799"
echo "  Admin:    http://localhost:18799/admin.html"
echo "  Logs:     journalctl -u $SERVICE_NAME -f"
echo "  Config:   $INSTALL_DIR/config.json"
echo "  Stop:     sudo systemctl stop $SERVICE_NAME"
echo "  Remove:   sudo bash $0 --uninstall"
echo ""

# ── Check for Tailscale Mesh VPN ──────────────────────────────────────────────
if [[ -t 0 ]] && ! command -v tailscale &>/dev/null; then
    echo ""
    warn "For secure remote access without port-forwarding, we highly recommend Tailscale."
    read -p "Would you like to install Tailscale securely now? (y/n): " -r response
    if [[ "$response" =~ ^[Yy]$ ]]; then
        info "Installing Tailscale..."
        curl -fsSL https://tailscale.com/install.sh | sh
        ok "Tailscale installed! Run 'sudo tailscale up' to join your secure tailnet."
    fi
fi
