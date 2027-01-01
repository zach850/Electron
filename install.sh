#!/usr/bin/env bash
set -euo pipefail

# Electron — One-Line Linux Installer (x64, self-contained — zero .NET install required!)
# Usage:
#   curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash
#   curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash -s -- --check
#   curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash -s -- --uninstall

REPO="zach850/Electron"
INSTALL_DIR="${HOME}/.local/share/electron"
BIN_DIR="${HOME}/.local/bin"
APP_DIR="${HOME}/.local/share/applications"
AUTOSTART_DIR="${XDG_CONFIG_HOME:-${HOME}/.config}/autostart"
ICON_DIR="${HOME}/.local/share/icons/hicolor/256x256/apps"

if [[ "${1:-}" == "--check" ]]; then
  LOCAL_VER="not installed"
  if [[ -f "$INSTALL_DIR/version.txt" ]]; then
    LOCAL_VER="$(cat "$INSTALL_DIR/version.txt")"
  elif [[ -x "$INSTALL_DIR/Electron" ]]; then
    LOCAL_VER="installed (unknown tag)"
  fi
  LATEST_VER="$(curl -fsSL "https://api.github.com/repos/${REPO}/releases/latest" \
    | grep -Eo '"tag_name"\s*:\s*"[^"]+"' | head -n 1 | cut -d'"' -f4 || echo "unknown")"
  echo "Electron (Linux) — Installed: ${LOCAL_VER} | Latest: ${LATEST_VER}"
  if [[ "$LOCAL_VER" == "$LATEST_VER" && "$LATEST_VER" != "unknown" ]]; then
    echo "You are on the latest version."
  else
    echo "Update with: curl -fsSL https://raw.githubusercontent.com/${REPO}/main/install.sh | bash"
  fi
  exit 0
fi

if [[ "${1:-}" == "--uninstall" ]]; then
  echo "Removing Electron..."
  if [[ -f /etc/systemd/system/electron-daemon.service || -f /etc/udev/rules.d/99-electron-tuning.rules ]]; then
    echo "Removing background tuning daemon & udev rules (requires sudo)..."
    sudo systemctl disable --now electron-daemon.service 2>/dev/null || true
    sudo rm -f /etc/systemd/system/electron-daemon.service /etc/udev/rules.d/99-electron-tuning.rules /usr/local/bin/electron-daemon
    sudo systemctl daemon-reload 2>/dev/null || true
  fi
  rm -rf "$INSTALL_DIR" "$BIN_DIR/electron" "$APP_DIR/electron.desktop" "$AUTOSTART_DIR/electron.desktop" "$ICON_DIR/electron.png"
  echo "Electron removed cleanly."
  exit 0
fi

echo ""
echo "  ⚡ Electron — Native Linux Gaming & GPU Control Center"
echo "  Repository: https://github.com/${REPO}"
echo ""

ARCH="$(uname -m)"
if [[ "$ARCH" != "x86_64" ]]; then
  echo "Error: Prebuilt Linux releases currently support x86_64 (detected: $ARCH)."
  echo "You can build from source with .NET 9 SDK: dotnet publish Electron.Linux/Electron.Linux.csproj -c Release"
  exit 1
fi

TMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TMP_DIR"' EXIT

echo "[1/3] Fetching latest Linux release from GitHub..."
RELEASE_JSON="$(curl -fsSL "https://api.github.com/repos/${REPO}/releases/latest" || true)"
LATEST_TAG="$(printf '%s' "$RELEASE_JSON" | grep -Eo '"tag_name"\s*:\s*"[^"]+"' | head -n 1 | cut -d'"' -f4 || echo "source")"
DOWNLOAD_URL="$(printf '%s' "$RELEASE_JSON" | grep -Eo 'https://[^"]+Electron-Linux-x64\.tar\.gz' | head -n 1 || true)"

pkill -x Electron >/dev/null 2>&1 || true

if [[ -z "$DOWNLOAD_URL" ]]; then
  echo "No prebuilt Linux release tarball found yet — checking for local .NET 9 SDK to build from source..."
  if command -v dotnet >/dev/null 2>&1; then
    git clone --depth 1 "https://github.com/${REPO}.git" "$TMP_DIR/src"
    dotnet publish "$TMP_DIR/src/Electron.Linux/Electron.Linux.csproj" \
      -c Release -r linux-x64 --self-contained true \
      -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
      -p:PublishReadyToRun=true \
      -o "$TMP_DIR/out"
    mkdir -p "$INSTALL_DIR"
    cp -f "$TMP_DIR/out/Electron" "$INSTALL_DIR/Electron"
    cp -f "$TMP_DIR/src/Assets/electron.png" "$INSTALL_DIR/electron.png"
  else
    echo "Error: Could not find Electron-Linux-x64.tar.gz release asset and dotnet SDK is not installed."
    echo "Wait a moment for GitHub Actions to finish publishing the release, or install dotnet-sdk-9.0."
    exit 1
  fi
else
  echo "      Downloading $DOWNLOAD_URL"
  curl -fL "$DOWNLOAD_URL" -o "$TMP_DIR/electron-linux.tar.gz"
  mkdir -p "$INSTALL_DIR"
  tar -xzf "$TMP_DIR/electron-linux.tar.gz" -C "$INSTALL_DIR"
fi

chmod +x "$INSTALL_DIR/Electron"
printf '%s' "${LATEST_TAG:-v1.2.0}" > "$INSTALL_DIR/version.txt"

echo "[2/3] Creating launcher (~/.local/bin/electron & desktop entry)..."
mkdir -p "$BIN_DIR" "$APP_DIR" "$AUTOSTART_DIR" "$ICON_DIR"
ln -sf "$INSTALL_DIR/Electron" "$BIN_DIR/electron"

if [[ -f "$INSTALL_DIR/electron.png" ]]; then
  cp -f "$INSTALL_DIR/electron.png" "$ICON_DIR/electron.png"
fi

cat > "$APP_DIR/electron.desktop" <<EOF
[Desktop Entry]
Name=Electron
Comment=Ultra-Lightweight Native PC Gaming & GPU Control Center
Exec=${INSTALL_DIR}/Electron
Icon=${INSTALL_DIR}/electron.png
Terminal=false
Type=Application
Categories=Utility;System;Game;
StartupWMClass=Electron
EOF

cp -f "$APP_DIR/electron.desktop" "$AUTOSTART_DIR/electron.desktop"
printf 'X-GNOME-Autostart-enabled=true\n' >> "$AUTOSTART_DIR/electron.desktop"

update-desktop-database "$APP_DIR" >/dev/null 2>&1 || true

echo "[3/3] Done!"
echo ""
echo "  Launch Electron from your app menu, or run:"
echo "    electron                      (opens immediately as your normal user)"
echo "    electron --install-daemon     (optional 1-time setup: zero-password tuning on every launch!)"
echo ""
echo "  You can also click 'Enable Tuning' inside the app to enable the background tuning daemon in 1 click."
echo "  Tip: Ensure ~/.local/bin is in your PATH."
