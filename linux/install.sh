#!/bin/sh
# Installs OpenBoard for this user: the `openboard` executable (the app, and the agent command when
# given arguments), a desktop entry, and the icon. Nothing needs root.
#
# From a release download: run ./install.sh in the unpacked folder; it installs the binary beside it.
# From the source: it builds first. Needs Rust (rustup) and the GTK 4 headers:
#   sudo apt install build-essential libgtk-4-dev
# The font and the other app icons are inside the binary.
set -eu
cd "$(dirname "$0")"

if [ -x ./openboard ] && [ -f ./openboard.png ]; then
  binary=./openboard icon=./openboard.png
else
  if ! command -v cargo >/dev/null 2>&1; then
    echo "Rust's cargo is required to build OpenBoard. Install the stable toolchain from https://rustup.rs and try again." >&2
    exit 1
  fi
  if ! command -v pkg-config >/dev/null 2>&1 || ! pkg-config --atleast-version=4.12 gtk4; then
    echo "GTK 4.12 development files are required to build OpenBoard." >&2
    echo "Install libgtk-4-dev (Ubuntu/Debian), gtk4 (Arch), or gtk4-devel (Fedora)." >&2
    exit 1
  fi
  cargo build --release --locked
  binary=target/release/openboard icon=../site/shared/icons/columns-dark.png
fi

bin="${XDG_BIN_HOME:-$HOME/.local/bin}"
data="${XDG_DATA_HOME:-$HOME/.local/share}"
id=io.github.igorsyrbu.OpenBoard

install -Dm755 "$binary" "$bin/openboard"
# An icon already chosen in Settings stays.
[ -f "$data/icons/hicolor/256x256/apps/$id.png" ] || install -Dm644 "$icon" "$data/icons/hicolor/256x256/apps/$id.png"
mkdir -p "$data/applications"
# The full path: launchers don't always have ~/.local/bin on their PATH.
cat > "$data/applications/$id.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=OpenBoard
Comment=Plan. Organize. Execute.
Exec=$bin/openboard
Icon=$id
Categories=Office;ProjectManagement;
StartupWMClass=$id
DESKTOP

echo "installed $bin/openboard"
