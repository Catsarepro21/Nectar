#!/usr/bin/env bash
set -euo pipefail

# Headless macOS server installer for nectar-clipd (Nectar Universal Clipboard Bridge)
# Compiles nectar-clipd.swift and installs a LaunchAgent so it runs silently at login
# with zero UI — bridging Windows <-> Mac <-> iPhone Universal Clipboard over Tailscale.
#
# Supports BOTH positional arguments and environment variables:
#   ./install-launchagent.sh http://<windows-tailscale-ip>:52917 <SHARED_SECRET> [52917]
# OR:
#   NECTAR_CLIP_PEER='http://<windows-tailscale-ip>:52917' \
#   NECTAR_CLIP_SECRET='<SHARED_SECRET>' \
#   NECTAR_CLIP_PORT='52917' \
#   ./install-launchagent.sh

if [[ $# -ge 2 ]]; then
  PEER="${NECTAR_CLIP_PEER:-$1}"
  SECRET="${NECTAR_CLIP_SECRET:-$2}"
  PORT="${NECTAR_CLIP_PORT:-${3:-52917}}"
else
  PEER="${NECTAR_CLIP_PEER:-}"
  SECRET="${NECTAR_CLIP_SECRET:-}"
  PORT="${NECTAR_CLIP_PORT:-52917}"
fi

if [[ -z "$SECRET" ]]; then
  echo "Usage:"
  echo "  ./install-launchagent.sh 'http://<windows-tailscale-ip>:52917' '<SHARED_SECRET>' [52917]"
  echo "Or with environment variables:"
  echo "  NECTAR_CLIP_SECRET='<SHARED_SECRET>' \"
  echo "  NECTAR_CLIP_PEER='http://<windows-tailscale-ip>:52917' \"
  echo "  NECTAR_CLIP_PORT='52917' \"
  echo "  bash install-launchagent.sh"
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SRC="$SCRIPT_DIR/nectar-clipd.swift"
BIN_DIR="$HOME/.local/bin"
BIN="$BIN_DIR/nectar-clipd"
PLIST="$HOME/Library/LaunchAgents/com.nectar.clipd.plist"

mkdir -p "$BIN_DIR" "$HOME/Library/LaunchAgents" "$HOME/Library/Logs"

echo "Compiling nectar-clipd..."
swiftc -O "$SRC" -o "$BIN"
chmod +x "$BIN"

cat > "$PLIST" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>
  <string>com.nectar.clipd</string>
  <key>ProgramArguments</key>
  <array>
    <string>$BIN</string>
  </array>
  <key>EnvironmentVariables</key>
  <dict>
    <key>NECTAR_CLIP_PORT</key>
    <string>$PORT</string>
    <key>NECTAR_CLIP_PEER</key>
    <string>$PEER</string>
    <key>NECTAR_CLIP_SECRET</key>
    <string>$SECRET</string>
  </dict>
  <key>RunAtLoad</key>
  <true/>
  <key>KeepAlive</key>
  <true/>
  <key>StandardOutPath</key>
  <string>$HOME/Library/Logs/nectar-clipd.out.log</string>
  <key>StandardErrorPath</key>
  <string>$HOME/Library/Logs/nectar-clipd.err.log</string>
</dict>
</plist>
EOF

chmod 600 "$PLIST"

UID_NUM="$(id -u)"
launchctl bootout "gui/$UID_NUM" "$PLIST" 2>/dev/null || launchctl unload "$PLIST" 2>/dev/null || true
launchctl bootstrap "gui/$UID_NUM" "$PLIST" 2>/dev/null || launchctl load "$PLIST"

echo "Installed and started com.nectar.clipd on port $PORT (plist permissions set to 600)."
echo "Peer URL: ${PEER:-'(not set — receive-only until NECTAR_CLIP_PEER is set)'}"
echo "Logs:     ~/Library/Logs/nectar-clipd.err.log"
