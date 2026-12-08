# Fork updates

The original upstream installation path remains disabled. The new About page performs a manual HTTPS request to the public Catsarepro21/Nectar release API only. It accepts non-draft releases with canonical tags nectar-dev-<GitHub Actions run ID> and an asset named Nectar-Dev.zip. CI embeds its run ID in the executable. No automatic network checks, disk writes, downloads, driver changes, elevation, or executable replacement are introduced.

## Promote a release
After reviewing the Windows CI results and intended commit, obtain the desktop artifact from that run. Verify the executable SHA256 against SHA256SUMS.txt. Create a draft release on Catsarepro21/Nectar at the exact built commit, tagged nectar-dev-<run ID>. Upload the original desktop ZIP as Nectar-Dev.zip (including the executable, license and checksum). Document known limitations and test results. Publish only after explicit review. The app will then discover it via Settings > About > Check for Updates.

Quit Nectar cleanly before replacing its portable executable; retain the previous executable for rollback. Verify the checksum of the replacement. Do not run both shells at once.

## Future signed installation
Full in-app download/install requires fork-owned signing keys, an authenticated update manifest, reproducible signed packages, verified recovery and portable vs installed lifecycle. The current checker does not authenticate an executable signature or install anything. SHA256 alone is not publisher authentication. Do not enable FORK_UPDATES_ENABLED with the upstream key/endpoint. Do not share signing private keys in chat or commit them to Git. No release has yet been published.
