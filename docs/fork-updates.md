# Private Windows builds

Settings → About → Browse Windows builds opens the successful candidate runs in your browser. Sign in to GitHub with an account that has access to Catsarepro21/Nectar. About displays the current build’s Actions run ID when the build embeds one.

1. Open the intended successful Windows development build. Confirm its branch and commit against the release notes.
2. Download the `Nectar-Windows-nectar-rc-integration` artifact from the run. Extract the entire ZIP into a new folder.
3. Compare the SHA-256 of `Nectar-Dev.exe` and the companion files with `SHA256SUMS.txt`. `BUILD-INFO.txt` records the source commit and Actions run. Keep the manifest with the files.
4. Quit Nectar from its tray menu. Keep the old build directory, then start the new `Nectar-Dev.exe`. Keep the companion subdirectory alongside the executable. An installed copy can stay in place while you evaluate the portable build.
5. If the new build fails, quit it and start your previous executable with its original companion folder. If you use the same Nectar settings profile for both builds, take a separate backup before testing. The Settings export contains portable preferences and excludes accounts and credentials.

```powershell
Get-FileHash -LiteralPath .\Nectar-Dev.exe -Algorithm SHA256
Get-Content -LiteralPath .\SHA256SUMS.txt
```

## Automatic installation

Automatic installation stays disabled while the fork lacks its own signed update feed and installer recovery path. The private artifact flow uses the browser’s existing GitHub session. A future automatic updater needs an authenticated distribution endpoint, a fork-controlled signing key, replacement and rollback tests for installed and portable builds, and a manifest the client can verify before installation.
