# Nectar Universal Clipboard Bridge (`nectar-clip-bridge`)

Lightweight, zero-dependency native Swift daemon (~5 MB RAM, 0 disk I/O) that syncs `NSPasteboard` (text & PNG images) bidirectionally between macOS and Nectar WinUI 3 over Tailscale/LAN using HMAC-SHA256 authentication.

Because macOS's built-in **Universal Clipboard** automatically syncs `NSPasteboard` with your iPhone/iPad, bridging Windows ↔ Mac gives you seamless **Windows ↔ Mac ↔ iPhone** clipboard sync with zero iOS apps and zero JVM bloat.

## Setup (2 Minutes)

1. In **Nectar Settings → Universal Clipboard Sync**:
   - Click **Generate** to create a shared secret (stored DPAPI-encrypted on Windows).
   - Set **Mac Peer URL** to `http://<mac-tailscale-ip>:52917`.
   - Toggle **Enable Clipboard Sync** on.
2. On your MacBook Air, run:
   ```bash
   chmod +x install-launchagent.sh
   ./install-launchagent.sh http://<windows-tailscale-ip>:52917 <SHARED_SECRET> 52917
   ```
3. Click **Test Connection** in Nectar Settings. Concealed/password-manager items (1Password, Keychain) are automatically ignored on both platforms.
