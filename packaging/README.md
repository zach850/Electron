# Packaging & Store Submission Guide

Every tagged GitHub Release (`v*`) automatically attaches **`SHA256SUMS.txt`** containing the SHA-256 hashes for all release binaries:

- `Electron-Standalone-win-x64.exe`
- `Electron-Portable-win-x64.zip`
- `Electron-Linux-x64.tar.gz`
- `Electron-Decky-Plugin.zip`

## 1. WinGet (`packaging/winget/`)
1. Copy the SHA-256 hash of `Electron-Standalone-win-x64.exe` from the GitHub Release's `SHA256SUMS.txt` into `zach850.Electron.installer.yaml`.
2. Validate locally with `winget validate --manifest packaging/winget/`.
3. Submit a PR to `microsoft/winget-pkgs` under `manifests/z/zach850/Electron/<version>/`.

## 2. Scoop (`packaging/scoop/electron.json`)
1. Copy the SHA-256 hash of `Electron-Portable-win-x64.zip` from `SHA256SUMS.txt` into `electron.json`.
2. Future releases auto-update via Scoop's `autoupdate` block directly against `SHA256SUMS.txt`.

## 3. Arch AUR (`packaging/aur/`)
1. Replace `SKIP` in `PKGBUILD` and `.SRCINFO` with the SHA-256 hash of `Electron-Linux-x64.tar.gz` from `SHA256SUMS.txt`.
2. Push to `ssh://aur@aur.archlinux.org/electron-bin.git` (binary installed as `/usr/bin/electron-gpu` so it never collides with the Node.js `electron` runtime package).

## 4. Decky Plugin Store (`Electron.Decky/`)
`Electron.Decky` meets Decky Plugin Database submission requirements:
- `plugin.json`: valid `name`, `author`, `flags: ["root"]`, `api_version: 1`, `publish.tags`, `publish.description`, and `publish.image`.
- `package.json` + `package-lock.json`: clean `@decky/rollup` build (`npm ci && npm run build`) producing `dist/index.js`.
- Pure stdlib Python backend (`main.py` + `py_modules/*.py`) with zero third-party pip dependencies and zero bundled native binaries.
- Submit by opening a PR against `SteamDeckHomebrew/decky-plugin-database` pointing to the `Electron.Decky/` subdirectory at a tagged release commit.
