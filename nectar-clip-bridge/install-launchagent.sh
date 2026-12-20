#!/usr/bin/env bash
set -euo pipefail

if [ $# -lt 2 ]; then
  echo "Usage: $0 <WINDOWS_TAILSCALE_URL> <SHARED_SECRET> [LISTEN_PORT]"
  echo "Example: $0 http://100.92.12.70:52917 my-secret-from-nectar 52917"
  exit 1
fi

PEER_URL="$1"
SECRET="$2"
PORT="${3:-52917}"
BIN_DIR="$HOME/.local/bin"
PLIST="$HOME/Library/LaunchAgents/com.nectar.clipd.plist"

mkdir -p "$BIN_DIR" "$HOME/Library/LaunchAgents"
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"

echo "Compiling nectar-clipd (native Swift, zero dependencies)..."
swiftc -O "$SCRIPT_DIR/nectar-clipd.swift" -o "$BIN_DIR/nectar-clipd"

cat > "$PLIST" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key>
    <string>com.nectar.clipd</string>
    <key>ProgramArguments</key>
    <array>
        <string>$BIN_DIR/nectar-clipd</string>
    </array>
    <key>EnvironmentVariables</key>
    <dict>
        <key>NECTAR_CLIP_PEER</key>
        <string>$PEER_URL</string>
        <key>NECTAR_CLIP_SECRET</key>
        <string>$SECRET</string>
        <key>NECTAR_CLIP_PORT</key>
        <string>$PORT</string>
    </dict>
    <key>RunAtLoad</key>
    <true/>
    <key>KeepAlive</key>
    <true/>
</dict>
</plist>
EOF

launchctl unload "$PLIST" 2>/dev/null || true
launchctl load "$PLIST"
echo "Installed and started com.nectar.clipd on port $PORT -> $PEER_URL"
