#!/bin/sh
# preremove.sh - Runs before the Debian/RPM package is removed
set -e

SERVICE_NAME="haven-server-cs"
INSTALL_DIR="/opt/haven-server-cs"

if command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ]; then
    systemctl stop "$SERVICE_NAME" >/dev/null 2>&1 || true
    systemctl disable "$SERVICE_NAME" >/dev/null 2>&1 || true

    if [ -x "$INSTALL_DIR/haven-server-cs" ]; then
        cd "$INSTALL_DIR"
        ./haven-server-cs uninstall-service >/dev/null 2>&1 || true
    fi

    systemctl daemon-reload >/dev/null 2>&1 || true
fi
