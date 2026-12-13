#!/usr/bin/env bash
# =============================================================================
# Haven Sovereign Full-Stack AI Suite — All-In-One Linux / macOS Installer
# Installs:
#   1. haven-server-cs   (.NET 10 End-User Web UI, Image Studio & Control Plane)
#   2. haven-cpp         (ISO C++20 LLM, SigLIP Vision, CUDA/TPU & 64-Bit HMB)
#   3. haven-diffusion   (ISO C++20 Clean-Room SD1.5/SDXL/FLUX + Multi-LoRA)
# into /opt/haven-suite with unified `haven-suite` CLI launcher.
# =============================================================================
set -euo pipefail

INSTALL_DIR="${HAVEN_INSTALL_DIR:-/opt/haven-suite}"
BUILD_TMP="$(mktemp -d)"
trap 'rm -rf "$BUILD_TMP"' EXIT

info() { echo -e "\033[0;36m[haven-suite]\033[0m $*"; }
ok()   { echo -e "\033[0;32m[haven-suite]\033[0m $*"; }
die()  { echo -e "\033[0;31m[error]\033[0m $*" >&2; exit 1; }

OS="$(uname -s)"; ARCH="$(uname -m)"
case "$OS-$ARCH" in
    Linux-x86_64)  RID="linux-x64"   ;;
    Linux-aarch64) RID="linux-arm64" ;;
    Darwin-x86_64) RID="osx-x64"     ;;
    Darwin-arm64)  RID="osx-arm64"   ;;
    *) die "Unsupported platform: $OS-$ARCH" ;;
esac

for cmd in git cmake dotnet; do
    command -v "$cmd" >/dev/null 2>&1 || die "Required build tool missing: $cmd"
done

info "Installing Haven Sovereign Full-Stack AI Suite ($RID) -> $INSTALL_DIR"
sudo mkdir -p "$INSTALL_DIR/bin" "$INSTALL_DIR/data" "$INSTALL_DIR/scripts" "$HOME/HavenSuite/models/llm" "$HOME/HavenSuite/models/diffusion" "$HOME/HavenSuite/models/loras"

# 1. Build haven-server-cs
info "[1/3] Cloning & publishing haven-server-cs..."
git clone --depth 1 https://github.com/ssfdre38/haven-server-cs.git "$BUILD_TMP/haven-server-cs"
dotnet publish "$BUILD_TMP/haven-server-cs/haven-server-cs.csproj" \
    -c Release -r "$RID" --self-contained true \
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true \
    -o "$BUILD_TMP/out-cs"
sudo cp -r "$BUILD_TMP/out-cs/"* "$INSTALL_DIR/"
sudo cp "$BUILD_TMP/haven-server-cs/scripts/haven-stack.sh" "$INSTALL_DIR/scripts/"
if [[ -d "$BUILD_TMP/haven-server-cs/scripts/whatsapp-bridge" ]]; then
    sudo mkdir -p "$INSTALL_DIR/scripts/whatsapp-bridge"
    for wf in index.js package.json README.md; do
        [[ -f "$BUILD_TMP/haven-server-cs/scripts/whatsapp-bridge/$wf" ]] && \
            sudo cp "$BUILD_TMP/haven-server-cs/scripts/whatsapp-bridge/$wf" "$INSTALL_DIR/scripts/whatsapp-bridge/$wf"
    done
fi
sudo chmod +x "$INSTALL_DIR/haven-server-cs" "$INSTALL_DIR/scripts/haven-stack.sh"

# 2. Build haven-cpp (haven-server + haven-cli)
info "[2/3] Cloning & compiling haven-cpp (ISO C++20)..."
git clone --depth 1 https://github.com/ssfdre38/haven-cpp.git "$BUILD_TMP/haven-cpp"
cmake -S "$BUILD_TMP/haven-cpp" -B "$BUILD_TMP/haven-cpp/build" -DCMAKE_BUILD_TYPE=Release
cmake --build "$BUILD_TMP/haven-cpp/build" --target haven-server -j"$(nproc 2>/dev/null || sysctl -n hw.ncpu)"
cmake --build "$BUILD_TMP/haven-cpp/build" --target haven-cli -j"$(nproc 2>/dev/null || sysctl -n hw.ncpu)" || true
sudo cp "$BUILD_TMP/haven-cpp/build/haven-server" "$INSTALL_DIR/bin/haven-server"
sudo chmod +x "$INSTALL_DIR/bin/haven-server"
if [[ -f "$BUILD_TMP/haven-cpp/build/haven-cli" ]]; then
    sudo cp "$BUILD_TMP/haven-cpp/build/haven-cli" "$INSTALL_DIR/bin/haven-cli"
    sudo chmod +x "$INSTALL_DIR/bin/haven-cli"
fi

# 3. Build haven-diffusion (haven-diff-server + haven-diff-cli)
info "[3/3] Cloning & compiling haven-diffusion (ISO C++20)..."
git clone --depth 1 https://github.com/ssfdre38/haven-diffusion.git "$BUILD_TMP/haven-diffusion"
cmake -S "$BUILD_TMP/haven-diffusion" -B "$BUILD_TMP/haven-diffusion/build" -DCMAKE_BUILD_TYPE=Release
cmake --build "$BUILD_TMP/haven-diffusion/build" -j"$(nproc 2>/dev/null || sysctl -n hw.ncpu)"
sudo cp "$BUILD_TMP/haven-diffusion/build/haven-diff-server" "$INSTALL_DIR/bin/haven-diff-server"
sudo chmod +x "$INSTALL_DIR/bin/haven-diff-server"
if [[ -f "$BUILD_TMP/haven-diffusion/build/haven-diff-cli" ]]; then
    sudo cp "$BUILD_TMP/haven-diffusion/build/haven-diff-cli" "$INSTALL_DIR/bin/haven-diff-cli"
    sudo chmod +x "$INSTALL_DIR/bin/haven-diff-cli"
fi

# Ensure non-root user owns install dir so SQLite, config.json & HMB vault write cleanly without sudo
sudo chown -R "$(id -un):$(id -gn)" "$INSTALL_DIR" "$HOME/HavenSuite"

# Seed default config.json & haven-cpp models_config.json if absent
if [[ ! -f "$INSTALL_DIR/config.json" ]]; then
    cat > "$INSTALL_DIR/config.json" <<EOF
{
  "Host": "127.0.0.1",
  "Port": 18799,
  "DatabasePath": "data/haven_server.db",
  "RequireAuth": true,
  "AllowRegistration": true,
  "HavenStack": {
    "AutoStart": true,
    "LlmUrl": "http://127.0.0.1:11436",
    "DiffusionUrl": "http://127.0.0.1:1235",
    "DiffusionPort": 1235,
    "HmbVaultPath": "$INSTALL_DIR/data/haven_vault.hmb",
    "ModelsDir": "$HOME/HavenSuite/models/llm",
    "DiffusionModelsDir": "$HOME/HavenSuite/models/diffusion",
    "DiffusionLorasDir": "$HOME/HavenSuite/models/loras"
  }
}
EOF
fi

if [[ ! -f "$INSTALL_DIR/bin/models_config.json" ]]; then
    cat > "$INSTALL_DIR/bin/models_config.json" <<EOF
{
  "directories": [
    "$HOME/HavenSuite/models/llm"
  ]
}
EOF
fi

# Symlink unified CLI commands
sudo ln -sf "$INSTALL_DIR/scripts/haven-stack.sh" /usr/local/bin/haven-suite
sudo ln -sf "$INSTALL_DIR/haven-server-cs" /usr/local/bin/haven-server-cs
sudo ln -sf "$INSTALL_DIR/bin/haven-server" /usr/local/bin/haven-server
sudo ln -sf "$INSTALL_DIR/bin/haven-diff-server" /usr/local/bin/haven-diff-server

ok "Haven AI Suite installed cleanly!"
ok "  Start full stack : haven-suite"
ok "  Starter models   : haven-suite --bootstrap-models  (or use 📦 Model Hub in Web UI)"
ok "  Status           : haven-suite --status"
ok "  Stop             : haven-suite --stop"
ok "  Web UI           : http://127.0.0.1:18799"
