# Nectar Universal Clipboard Bridge (`nectar-clip-bridge`)

Lightweight, zero-dependency native Swift daemon (~5 MB RAM, 0 disk I/O) that syncs `NSPasteboard` (text & PNG images) bidirectionally between macOS and Nectar WinUI 3 over Tailscale/LAN using HMAC-SHA256 authentication.

Because macOS's built-in **Universal Clipboard** automatically syncs `NSPasteboard` with your iPhone/iPad, bridging Windows ↔ Mac gives you seamless **Windows ↔ Mac ↔ iPhone** clipboard sync with zero iOS apps and zero JVM bloat.

## Setup (2 Minutes)

1. In **Nectar Settings → Connections → Universal Clipboard Sync**:
   - Click **Generate** to create a shared secret (stored DPAPI-encrypted on Windows).
   - Set **Mac Peer URL** to `http://<mac-tailscale-ip>:52917`.
   - Toggle **Enable Clipboard Sync** on.
2. Open Windows Firewall for inbound TCP port `52917` (scoped to Tailscale CGNAT `100.64.0.0/10` or Private networks) so Mac/iPhone → Windows pushes aren't blocked:
   ```powershell
   New-NetFirewallRule -DisplayName "Nectar Clipboard Sync" -Direction Inbound -Protocol TCP -LocalPort 52917 -RemoteAddress 100.64.0.0/10 -Action Allow
   ```
3. On your Mac (logged into an active macOS GUI session with Wi-Fi, Bluetooth, and Handoff enabled, and Xcode Command Line Tools installed for `swiftc`), run either:
   ```bash
   chmod +x install-launchagent.sh
   ./install-launchagent.sh 'http://<windows-tailscale-ip>:52917' '<SHARED_SECRET>' 52917
   ```
   Or using environment variables:
   ```bash
   NECTAR_CLIP_PEER='http://<windows-tailscale-ip>:52917' \
   NECTAR_CLIP_SECRET='<SHARED_SECRET>' \
   NECTAR_CLIP_PORT='52917' \
   bash install-launchagent.sh
   ```
   The installer compiles `~/.local/bin/nectar-clipd`, locks `~/Library/LaunchAgents/com.nectar.clipd.plist` to `chmod 600`, and loads the LaunchAgent.
4. Click **Test Connection** in Nectar Settings. Concealed/password-manager items (1Password, Keychain) are automatically ignored on both platforms.
