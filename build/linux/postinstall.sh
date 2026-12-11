#!/bin/sh
# postinstall.sh - Runs after the Debian/RPM package is installed
set -e

SERVICE_USER="haven-server-cs"
SERVICE_NAME="haven-server-cs"
INSTALL_DIR="/opt/haven-server-cs"

# Create a dedicated system user if not already present
if ! id "$SERVICE_USER" >/dev/null 2>&1; then
    useradd --system --no-create-home --shell /sbin/nologin "$SERVICE_USER"
fi

# Ensure ownership of the installation directory is set to the system user
chown -R "$SERVICE_USER:$SERVICE_USER" "$INSTALL_DIR"

# Register and start systemd service only when systemd is active (container-safe)
if command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ]; then
    cd "$INSTALL_DIR"
    ./haven-server-cs install-service
    systemctl daemon-reload
    systemctl enable "$SERVICE_NAME"
    systemctl restart "$SERVICE_NAME"
fi
