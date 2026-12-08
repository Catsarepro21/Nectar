# User-mode companion test package

Target: official NekoDrop 2.8.6, Windows x64. The source revision differs from the v2.8.6 tag only in documentation. This is an unsigned experimental patched user-mode assembly, not a driver, service, or installer. Do not use it with another version.

Prerequisite: an existing working official NekoDrop 2.8.6 environment, including its separately managed radio service and bundled runtime. Verify the official installation works before trying the companion. Do not change drivers or security settings to make this test work.

For a reversible test, quit the official NekoDrop client normally, keep the original installation untouched, and use a separate copy of the exact matching application directory. Replace only the client nekodrop.dll in the copy after comparing its SHA-256 to SHA256SUMS.txt. Launch that copy's nekodrop.exe with --nectar-bridge. The bridge-specific path skips startup/shell registration and automatic updater timer. Other ordinary upstream client behavior and configuration still apply. Use Nectar > Drop > Connect. Quit the companion normally before returning to the original installation. Never run multiple copies at once. If the copy cannot locate its existing dependencies or service, stop the test rather than changing system settings.

No automatic installation or driver changes are implemented. The pipe is restricted to the current user and the adapter exposes only bounded snapshots and visible native dialog actions; it is not authenticated to a particular executable. Native send confirmation is required. All runtime behavior, including compatibility with the official service and correct cleanup, must be verified on a real Windows machine before treating this as complete.

Upstream source: https://github.com/zheznanohana/nekodrop/tree/d37d6bf3bba450afc4d8e314bdbd2ed65b9605ee
Adapter source and build recipe are provided with the package. NekoDrop is GPL-2.0-only.
