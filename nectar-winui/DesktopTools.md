# Desktop tools

Open **Nectar Files**, **File Basket**, **Sort Downloads**, **Park Window** or **Shortcut Conflicts** from Spotlight. The Dock utility menu also opens Desktop tools.

## Files and the basket

- In Spotlight, search for a file and right-click a result to collect it or open radial actions. The Files tab also accepts a folder selection and supports filtering. It shows the first 100 matches.
- Hold a file over a folder or a breadcrumb for 620 ms to navigate in Nectar Files. Dropping there copies files. It leaves originals in place and stops if a filename already exists. A multi-file copy can finish partially.
- Drop files on the basket or click file names in Files. Drag **Drag all** into an app that accepts file drops, or use **Copy files**. The receiving app controls attachment support. Basket paths stay in memory for this session.
- In Files use **Paste PNG** or Ctrl+V outside text fields to name and save a clipboard bitmap. Existing files are never overwritten.

## Explorer

In **Keys**, turn on Explorer integration to add **Nectar file actions** for files and folders and **Paste screenshot here with Nectar** on folder backgrounds. Look under **Show more options** on Windows 11. The commands call your current Nectar executable. Disable this option before moving or removing the executable. Turn it back on in the new location. This uses per-user registrations and does not replace the system menu. Use local paths. The commands do not support network shares.

## Download review

**Sort** checks up to 150 recent files in the Windows Downloads folder. It reads the origin host from local zone metadata when available. Check individual proposals before choosing **Move selected**. Ambiguous files can stay where they are. Undo is available through this session, subject to name conflicts and changed files.

## Park a window

With the app active, invoke Spotlight and choose **Park Window**. Choose a phrase the title or completion notification will actually contain. If using notifications, check the sender display name and grant Windows notification access. A phrase match is a hint, not a guarantee the job succeeded. A minimized window is checked every two seconds while parked. Restore it manually to cancel or use **Restore all**. Apps that report no such signal need manual restoration.

## Keys

Enable **Ctrl+Alt+F8** here, then hold the chord to magnify a still view of the area around the cursor. Drag to draw arrows and release the chord to dismiss. Escape also dismisses. Gaming Mode suppresses the shortcut. Capture stays in memory.

Paste or import simple, unquoted CSV with one binding per line. The first field is an executable name or a wildcard. For example

```csv
code.exe,Ctrl+Alt+C,Copy reference
*,Alt+Shift+N,New item
```

Switch to the app with Keys open. Matching imported shortcuts appear in the panel. Save locally to persist the list. This does not discover app shortcuts automatically or change them.

## Everyday shortcuts

In **Desktop tools → Keys**, turn on the individual options you want. Magnetic window edges, Save As folder drops and the repeat capture shortcut start off.

- Hold a running Dock icon for about half a second to pick a window from its grid. Drag sideways to reorder a pin. Browser grouping depends on the profile identity Windows provides. Ambiguous unpinned browser windows get individual previews.
- Drop one image onto a compatible desktop editor pin to open it once. Supported targets include traditional Paint, Paint.NET, Krita, Photoshop, GIMP, Inkscape, Affinity Photo and ImageGlass executables. A compatible icon shows an Open image caption. Packaged launchers and pins without a known executable may not accept drops.
- With Nectar's Alt+Tab switcher open, press **H** to minimize the selected app's windows. Press H on that app again to restore just the windows Nectar minimized. This groups by executable, including all browser profiles. Windows can also restore them individually.
- With magnetic edges enabled, move a window within about 9 logical pixels of another window's facing edge. Keep pulling past that distance to release.

## Files and alerts

In Nectar Files, copy files in Explorer, navigate to a destination and choose **Paste files** or **Move here**. Move shows a confirmation with all original paths. Only files are supported. Name collisions stop the operation. If an error occurs partway through, earlier transfers remain in place.

Open **Smart folders** inside the folder to search. Pin a wildcard such as `*.pdf` and a rolling date range. Select the pin to run it again. Each search checks that directory only and shows the newest 200 matches. Pin definitions are saved locally. There is no background index.

In the Files and Basket right-click menus, hold **Alt** for Copy path in place of Copy name. In Alerts, use the menu beside a Windows notification to snooze Nectar banners from that sender for an hour or until local midnight. History and native Windows settings stay intact. Snoozes last for the current Nectar session.

With Save As drops enabled, supported English Windows Save As dialogs get a separate drop target. Switch to Explorer and drop one local folder or file there. Nectar tries to open the folder through the dialog’s address bar. If that control is unavailable, click the fallback button to replace the File name with the folder path, then press Enter in the field to navigate. Check the destination and filename before saving. Nectar never presses Save. Custom and elevated dialogs may be unavailable.

## Screenshots

In **Snip to Drop**, hold Space during selection to shift the rectangle. Release Space to resize again. If enabled, **Ctrl+Alt+F9** repeats the last ordinary snip at its original screen coordinates. Check your screen contents before repeating after a display change.

Drag the corner image into a chat or click the image to edit. Swipe the lower strip sideways or click it to dismiss. Draw a box, ellipse or arrow in a single stroke. Use **Original / Snap** to toggle smoothing on the latest stroke. **Save copy** stages a new PNG in Drop and keeps the original.

## Everyday controls

Open **Settings → Shortcuts & gestures**. You can also search Settings for “preview files”, “find cursor” or “snap windows”. Choose a result to focus its switch without changing it. Explorer previews, folder history, background dragging, pointer location, mixer memory and drag-through Dock start off. The switches take effect immediately. Press F1 in Spotlight to browse commands. Search by what you want to do: “spacebar preview,” “move here,” “connect services,” “hotkey conflicts,” and “notification center” are recognized in both normal search and Browse.

- Select one file in a single-tab Explorer file list and press Space. In Quick Look, use Left and Right for adjacent files and Esc or Space to close. You can also right-click a file in Spotlight or Nectar Files. Local images up to 32 MB and the first 32K characters of supported text files have previews. Other formats show details. Folder browsing is limited to 500 files plus the selected file.
- **Reopen closed Explorer folder** uses the last local path Nectar observed for a closed Explorer window. This is a session-only list of up to 12 windows. Closing a tab alone does not close its window.
- Point at a normal window, then hold Ctrl+Alt+F10 while moving the mouse. Release F10 to stop. Maximized windows are skipped.
- Shake the pointer sideways without holding a mouse button to highlight it. Shaking while dragging still opens the file ring if enabled. Choose **Share** there for Windows Share. Drag onto the notch for AirDrop.
- Hold a file over a running app on the Dock, pause over a preview, then drop into the actual app. A direct image drop on a supported editor still opens the image.
- Mixer memory records levels changed in Nectar and looks for a matching audio session when the app comes to the foreground. It preserves mute. Disabling memory erases saved levels.
- Use **Show or restore desktop** from Spotlight or the Dock menu. Windows controls the transition.
- In Nectar Files, right-click **Rename** to select the name before the final extension. **Undo** in Desktop tools and **Undo last Nectar change** in Spotlight share the last 20 supported changes. Each ordinary move is a separate entry. A download sort is one entry for the whole batch. Undo skips unavailable or conflicting destinations.
- In Settings, choose a glass style to preview its tint. Select **Apply style** to update Nectar.

## Trying the portable build

Exit any previous Nectar session. Extract the entire Windows x64 archive into a new folder and run **Nectar.exe** there. Keep the previous folder until you finish testing. To switch back, exit Nectar and launch the previous copy. Both builds use the same user settings. The unsigned test archive is for manual installation only.

If the taskbar disappears, press **Ctrl+Alt+Shift+T**. If Nectar has stopped responding, run **Restore-Taskbar.exe** in the extracted folder.

## Integration setup

Search for **Integration setup** in Spotlight. Open each row you want to configure. Check the BlueBubbles server address and credentials, run the separate Find My test, check NekoDrop for nearby transfers and review the hardware provider. A reachable port only confirms a network connection. Verify messages with a real incoming attachment and check the time on a device location before relying on it. The file ring uses Windows Share. Drag files to the notch for nearby transfer.

## Windows verification

CI extracts the portable archive, compares the installed files with the build and measures a warm launch. The update tests use fixture files to check replacement and rollback with a locked DLL. A separate test executable checks all nine notch tabs and exercises taskbar recovery on a disposable Windows desktop. It simulates the display, resume and Explorer notifications. The packaged application also takes ownership of the taskbar on the isolated runner, verifies a duplicate instance exits, gets forcibly terminated, and starts again. The watchdog must restore the taskbar after both exits. The visual test repeats notch and switcher openings to exercise resource cleanup.

The CI smoke path opens Shortcuts and returns to the basket. It searches Browse for Share, advances to another page, and exits Browse. On a desktop, also check rename and Space inside Explorer text fields, a cancelled share, a live cross-window drag, disconnecting a monitor, restarting Explorer and waking from sleep. Check the shortcut switches after a restart and use the performance harness for a multi-hour idle run.

## Getting started and diagnostics

Open **Get started** in Settings or Spotlight to practice a long press and a pointer shake. The three optional switches change real settings. Right-click a gesture to reset it. Wallpaper tint uses a local image at startup or when enabled. Choose **Resample** after changing your background.

Search Spotlight for **Run performance checks**, select a duration and start. A temporary window appears briefly. The results include memory use, UI queue timing, a GPU sample when available and a minimize/restore check. Fade timing is skipped when reduced motion is enabled. They do not measure GPU frame presentation, restart Explorer, or simulate sleep. NekoDrop is queried once, BlueBubbles checks TCP reachability of the configured server without sending credentials, and weather reports cached availability. Leave Settings open and the PC idle to measure idle use. Copy results before closing the window.

### Managed portable installation (development package)

The portable candidate artifact includes `install-portable.ps1`. Its optional manual Windows installer keeps the executable in a dedicated `app` subfolder and records installed files. It checks the ZIP's SHA-256 against the supplied checksum before extracting, upgrades through a separate staging directory, and refuses to remove modified or extra files in the managed folder. Keep personal files outside the managed `app` folder. Close Nectar before upgrading or uninstalling.

From PowerShell in the extracted candidate artifact folder, pass the full ZIP filename and the checksum in SHA256SUMS.txt:

```powershell
.\install-portable.ps1 -Action Install -InstallDir "$env:LOCALAPPDATA\NectarPortable" -Package ".\Nectar-2.0.0-winui.4-winui3-x64-portable-unsigned-dev.zip" -Sha256 "<checksum>"
```

Run the same command with `-Action Upgrade` for another verified development ZIP. Use `-Action Uninstall -InstallDir "$env:LOCALAPPDATA\NectarPortable"` to remove the managed files and retain profile settings. This is a manual development installer. Signed publishing and production updater verification remain separate.

The two-hour hosted workflow records real process CPU, working set, private memory, handles, I/O and GPU counters when available. A successful process survival check does not imply that all hardware, live integrations, or the idle memory target passed. For real-device testing, use the included performance script after a normal startup.

Paired-server requests do not follow redirects. Configure the final BlueBubbles endpoint (HTTPS when accessible over the Internet). Live weather estimates your location using HTTPS IP-geolocation providers, requests forecasts over HTTPS, keeps coordinates in memory, and displays unavailable or cached data when lookup fails. Clipboard sync remains opt-in and named-pipe access is restricted to the current Windows user.

## Release candidate check on your PC

The hosted Windows runner cannot verify your paired Mac, actual displays, or peripheral hardware. Use the portable candidate in a separate folder, and stop if a check fails. Do not send credentials or private message contents in a bug report.

| Check | Expected result |
| --- | --- |
| BlueBubbles | A notification from a known contact appears once, unread state clears when opened, and a new message arrives after a short server disconnect and reconnect. |
| Find My | A known device loads with a last-updated time; disconnecting the server does not replace its last known position with fabricated coordinates. |
| NekoDrop | Stage a harmless local test file twice, then send it to your own device. The shelf stays open, shows one copy, and reports delivery or failure. |
| Windows Share | Open the file ring and choose Share. Windows offers installed destinations, independent of NekoDrop. Cancel without sharing if you prefer. |
| SignalRGB | Select an already configured preset and restore the previous effect. On a free account or disconnected service, the app must not claim success when the provider rejects the request. |
| Displays and recovery | Check Dock and Notch with your real monitor scaling and sleep/wake, then test the emergency shortcut before enabling taskbar replacement. |
| Idle memory | Close auxiliary surfaces and allow the app to settle; use the included performance script with the Nectar process ID. Compare peak and private memory, not just Task Manager's instantaneous reading. |

The signed-package workflow is artifact-only and does not publish a release. It requires a valid Authenticode certificate and repository signing credentials. The unsigned candidate remains for manual testing only.
