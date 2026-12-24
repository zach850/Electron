#!/usr/bin/env bash
# Electron.Decky deploy script
#   Step 1 (as your user):  ./deploy-decky.sh build
#   Step 2 (as root):       sudo ./deploy-decky.sh install
#   Or both:                ./deploy-decky.sh        (builds, then prompts for sudo to install)
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PLUGIN_DIR="$SCRIPT_DIR/Electron.Decky"
REAL_USER="${SUDO_USER:-$USER}"
REAL_HOME="$(getent passwd "$REAL_USER" | cut -d: -f6)"
TARGET_DIR="${DECKY_PLUGIN_DIR:-$REAL_HOME/homebrew/plugins/Electron}"

build() {
  if [ "$(id -u)" -eq 0 ]; then
    echo "✖ Don't build as root (it would create root-owned files in your repo). Run: ./deploy-decky.sh build" >&2
    exit 1
  fi
  echo "==> Building Electron.Decky frontend..."
  cd "$PLUGIN_DIR"
  [ -d node_modules ] || npm install
  npm run build
  echo "==> Running Python HandheldEngine tests..."
  python3 -m unittest discover -s tests -p 'test_*.py'
}

install_plugin() {
  if [ "$(id -u)" -ne 0 ]; then
    echo "✖ Install requires root (Decky's plugin folder is root-owned). Run: sudo ./deploy-decky.sh install" >&2
    exit 1
  fi
  [ -f "$PLUGIN_DIR/dist/index.js" ] || { echo "✖ dist/index.js missing — run ./deploy-decky.sh build first" >&2; exit 1; }
  echo "==> Installing Electron plugin to $TARGET_DIR..."
  rm -rf "$TARGET_DIR"
  install -d "$TARGET_DIR/dist" "$TARGET_DIR/py_modules"
  install -m 644 "$PLUGIN_DIR/plugin.json" "$PLUGIN_DIR/package.json" "$PLUGIN_DIR/main.py" "$TARGET_DIR/"
  install -m 644 "$PLUGIN_DIR/dist/index.js" "$TARGET_DIR/dist/"
  install -m 644 "$PLUGIN_DIR/py_modules/__init__.py" "$PLUGIN_DIR/py_modules/handheld_engine.py" "$PLUGIN_DIR/py_modules/frametime_monitor.py" "$PLUGIN_DIR/py_modules/handheld_tools.py" "$TARGET_DIR/py_modules/"
  echo "==> Restarting Decky Loader..."
  systemctl restart plugin_loader || echo "⚠ Could not restart plugin_loader — reboot or restart Decky manually."
  echo "✔ Electron deployed. Open the Quick Access Menu (...) → Decky (plug icon) → Electron."
}

case "${1:-all}" in
  build) build ;;
  install) install_plugin ;;
  all) build; sudo "$0" install ;;
  *) echo "Usage: $0 [build|install|all]" >&2; exit 1 ;;
esac
