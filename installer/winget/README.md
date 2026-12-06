# Official `winget` Package (`heart2gabs.down2u`)

This folder contains the official WinGet 1.6 multi-file manifests for `winget install heart2gabs.down2u`.

## First-Time Submission to `microsoft/winget-pkgs`

1. Publish the `v2.0.0` GitHub Release (so `down2u-Setup-2.0.0-win-x64.exe` and `CHECKSUMS.txt` are live).
2. Copy the 64-char SHA-256 of `down2u-Setup-2.0.0-win-x64.exe` from `CHECKSUMS.txt` into `heart2gabs.down2u.installer.yaml` (or use `wingetcreate new https://github.com/heart2gabs/down2u/releases/download/v2.0.0/down2u-Setup-2.0.0-win-x64.exe`).
3. Validate locally with `winget validate --manifest .\installer\winget\manifests\h\heart2gabs\down2u\2.0.0`.
4. Open a PR to `microsoft/winget-pkgs` adding `manifests/h/heart2gabs/down2u/2.0.0/`.

## Automated Updates on Every Future Release

`.github/workflows/release.yml` includes the `publish-winget` job powered by `vedantmgoyal9/winget-releaser@v2`.
Add a GitHub Actions repository secret named `WINGET_TOKEN` (a classic PAT with `public_repo` scope on a fork of `microsoft/winget-pkgs`), and every new `v*.*.*` tag will automatically open an update PR to `microsoft/winget-pkgs`.
