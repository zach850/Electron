#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PLUGIN_DIR="$SCRIPT_DIR/Electron.Decky"
TARGET_DIR="${DECKY_PLUGIN_DIR:-$HOME/homebrew/plugins/Electron}"

echo "==> Building Electron.Decky frontend..."
cd "$PLUGIN_DIR"
if [ ! -d node_modules ]; then
  npm install
fi
npm run build

echo "==> Running Python HandheldEngine unit tests..."
python3 -m unittest discover -s tests -p 'test_*.py' -v

echo "==> Deploying Electron plugin to $TARGET_DIR..."
mkdir -p "$TARGET_DIR/dist" "$TARGET_DIR/py_modules"
cp -f plugin.json package.json main.py "$TARGET_DIR/"
cp -f dist/index.js "$TARGET_DIR/dist/"
cp -f py_modules/__init__.py py_modules/handheld_engine.py "$TARGET_DIR/py_modules/"

echo "✔ Electron.Decky deployed to $TARGET_DIR!"
echo "  Restart Decky Loader (sudo systemctl restart plugin_loader) or switch to Gaming Mode to see Electron in the Quick Access Menu (...)."
