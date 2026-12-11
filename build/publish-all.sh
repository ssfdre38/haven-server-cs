#!/usr/bin/env bash
# publish-all.sh — Build self-contained single-file binaries for all targets.
# Usage: bash build/publish-all.sh [version]
set -euo pipefail

VERSION="${1:-2.0.6}"
NUMERIC="${VERSION#v}"
TAG="v${NUMERIC}"
OUTDIR="build/dist"
PROJ="haven-server-cs.csproj"

TARGETS=(
    "win-x64"
    "linux-x64"
    "linux-arm64"
    "osx-x64"
    "osx-arm64"
)

for rid in "${TARGETS[@]}"; do
    out="$OUTDIR/$rid"
    echo ""
    echo "=== Publishing $rid ==="

    dotnet publish "$PROJ" \
        -c Release \
        -r "$rid" \
        --self-contained true \
        -p:PublishSingleFile=true \
        -p:EnableCompressionInSingleFile=true \
        -p:AssemblyVersion="$NUMERIC" \
        -p:FileVersion="$NUMERIC" \
        -p:InformationalVersion="$TAG" \
        -o "$out"

    # Ensure executable bit + include install scripts + normalise Plugins casing
    [[ -f "$out/haven-server-cs" ]] && chmod +x "$out/haven-server-cs"
    mkdir -p "$out/build/linux"
    cp "$(dirname "$0")/linux/install.sh" "$out/build/linux/install.sh"
    chmod +x "$out/build/linux/install.sh"
    if [[ -d "$(dirname "$0")/macos" ]]; then
        mkdir -p "$out/build/macos"
        cp "$(dirname "$0")/macos/install.sh" "$out/build/macos/install.sh" 2>/dev/null || true
        chmod +x "$out/build/macos/install.sh" 2>/dev/null || true
    fi
    if [[ -d "$out/Plugins" && ! -d "$out/plugins" ]]; then
        mv "$out/Plugins" "$out/plugins"
    fi

    # Zip the output
    zipname="haven-server-cs-${TAG}-${rid}.zip"
    zippath="$OUTDIR/$zipname"
    rm -f "$zippath"
    (cd "$out" && zip -r "../$zipname" .)
    echo "  -> $zippath"
done

echo ""
echo "All targets built successfully."
echo "Artifacts in: $OUTDIR"
