#!/usr/bin/env bash
set -euo pipefail

VERSION="0.5.0"
PUBLISH_DIR=""
OUTPUT_DIR=""
ARCH="amd64"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --version)
      VERSION="$2"
      shift 2
      ;;
    --publish-dir)
      PUBLISH_DIR="$2"
      shift 2
      ;;
    --output-dir)
      OUTPUT_DIR="$2"
      shift 2
      ;;
    --arch)
      ARCH="$2"
      shift 2
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 1
      ;;
  esac
done

if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "Invalid semantic version: $VERSION (expected MAJOR.MINOR.PATCH)" >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

if [[ -z "$PUBLISH_DIR" ]]; then
  PUBLISH_DIR="$REPO_ROOT/artifacts/publish-linux"
fi

if [[ -z "$OUTPUT_DIR" ]]; then
  OUTPUT_DIR="$REPO_ROOT/artifacts/deb"
fi

if [[ ! -f "$PUBLISH_DIR/OpenQCY.Desktop" ]]; then
  echo "Published Linux binary not found at: $PUBLISH_DIR/OpenQCY.Desktop" >&2
  exit 1
fi

mkdir -p "$OUTPUT_DIR"
STAGE_DIR="$(mktemp -d)"
trap 'rm -rf "$STAGE_DIR"' EXIT

mkdir -p \
  "$STAGE_DIR/DEBIAN" \
  "$STAGE_DIR/opt/openqcy-desktop" \
  "$STAGE_DIR/usr/bin" \
  "$STAGE_DIR/usr/share/applications" \
  "$STAGE_DIR/usr/share/pixmaps" \
  "$STAGE_DIR/usr/share/doc/openqcy-desktop"

# Copy self-contained Avalonia runtime and app payload (exclude debug symbols)
cp -a "$PUBLISH_DIR/." "$STAGE_DIR/opt/openqcy-desktop/"
find "$STAGE_DIR/opt/openqcy-desktop" -type f \( -name '*.pdb' -o -name '*.dbg' \) -delete
chmod 0755 "$STAGE_DIR/opt/openqcy-desktop/OpenQCY.Desktop"

# Launcher script on PATH
cat > "$STAGE_DIR/usr/bin/openqcy-desktop" <<'EOF'
#!/usr/bin/env bash
exec /opt/openqcy-desktop/OpenQCY.Desktop "$@"
EOF
chmod 0755 "$STAGE_DIR/usr/bin/openqcy-desktop"

# Desktop entry
install -m 0644 "$SCRIPT_DIR/openqcy-desktop.desktop" "$STAGE_DIR/usr/share/applications/openqcy-desktop.desktop"

# App icons (resized to standard Freedesktop hicolor sizes when Pillow or ImageMagick is available)
ICON_SRC="$REPO_ROOT/Assets/AppIcon-v2.png"
if [[ ! -f "$ICON_SRC" ]]; then
  echo "App icon not found at: $ICON_SRC" >&2
  exit 1
fi

install -m 0644 "$ICON_SRC" "$STAGE_DIR/usr/share/pixmaps/openqcy-desktop.png"

install_icons() {
  if command -v python3 >/dev/null 2>&1 && python3 -c "import PIL" >/dev/null 2>&1; then
    python3 - "$ICON_SRC" "$STAGE_DIR" <<'PY'
import os, sys
from PIL import Image
src, stage = sys.argv[1], sys.argv[2]
img = Image.open(src).convert("RGBA")
for size in (48, 64, 128, 256, 512):
    out_dir = os.path.join(stage, "usr", "share", "icons", "hicolor", f"{size}x{size}", "apps")
    os.makedirs(out_dir, exist_ok=True)
    resized = img.resize((size, size), Image.Resampling.LANCZOS)
    out_path = os.path.join(out_dir, "openqcy-desktop.png")
    resized.save(out_path, "PNG")
    os.chmod(out_path, 0o644)
PY
  elif command -v convert >/dev/null 2>&1; then
    for size in 48 64 128 256 512; do
      out_dir="$STAGE_DIR/usr/share/icons/hicolor/${size}x${size}/apps"
      mkdir -p "$out_dir"
      convert "$ICON_SRC" -resize "${size}x${size}" "$out_dir/openqcy-desktop.png"
      chmod 0644 "$out_dir/openqcy-desktop.png"
    done
  else
    mkdir -p "$STAGE_DIR/usr/share/icons/hicolor/256x256/apps"
    install -m 0644 "$ICON_SRC" "$STAGE_DIR/usr/share/icons/hicolor/256x256/apps/openqcy-desktop.png"
  fi
}

install_icons

# Copyright / License
cat > "$STAGE_DIR/usr/share/doc/openqcy-desktop/copyright" <<EOF
Format: https://www.debian.org/doc/packaging-manuals/copyright-format/1.0/
Upstream-Name: openqcy-desktop
Source: https://github.com/LeoMartlns/OpenQCY-Desktop-n65

Files: *
Copyright: 2026 GiorgioRafael, MatheusFerreiraS, and OpenQCY contributors
License: MIT
EOF
sed -e 's/^$/./' -e 's/^/ /' "$REPO_ROOT/LICENSE" >> "$STAGE_DIR/usr/share/doc/openqcy-desktop/copyright"
chmod 0644 "$STAGE_DIR/usr/share/doc/openqcy-desktop/copyright"

INSTALLED_SIZE="$(du -sk "$STAGE_DIR" | awk '{print $1}')"

cat > "$STAGE_DIR/DEBIAN/control" <<EOF
Package: openqcy-desktop
Version: ${VERSION}
Section: sound
Priority: optional
Architecture: ${ARCH}
Installed-Size: ${INSTALLED_SIZE}
Maintainer: OpenQCY Community <https://github.com/LeoMartlns/OpenQCY-Desktop-n65>
Homepage: https://github.com/LeoMartlns/OpenQCY-Desktop-n65
Depends: bluez, libfontconfig1, libice6, libsm6, libx11-6, libx11-xcb1, libxrandr2, libxi6, libxcursor1, libstdc++6, zlib1g, libicu76 | libicu74 | libicu72 | libicu70 | libicu67 | libicu66
Recommends: libayatana-appindicator3-1 | libappindicator3-1
Description: Open-source desktop controller for QCY MeloBuds earbuds
 OpenQCY Desktop lets you control QCY MeloBuds N70 and QCY MeloBuds N65
 earbuds over Bluetooth LE (BlueZ D-Bus), including Game Mode, ANC and
 Transparency modes, Equalizer presets and custom curves, touch gestures,
 battery monitoring, and system tray controls.
EOF
chmod 0644 "$STAGE_DIR/DEBIAN/control"

cat > "$STAGE_DIR/DEBIAN/postinst" <<'EOF'
#!/usr/bin/env bash
set -e
if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database -q /usr/share/applications || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
fi
exit 0
EOF
chmod 0755 "$STAGE_DIR/DEBIAN/postinst"

cat > "$STAGE_DIR/DEBIAN/postrm" <<'EOF'
#!/usr/bin/env bash
set -e
if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database -q /usr/share/applications || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
fi
exit 0
EOF
chmod 0755 "$STAGE_DIR/DEBIAN/postrm"

DEB_PATH="$OUTPUT_DIR/openqcy-desktop_${VERSION}_${ARCH}.deb"
rm -f "$DEB_PATH"

dpkg-deb --root-owner-group --build "$STAGE_DIR" "$DEB_PATH"

echo "Built package: $DEB_PATH"
dpkg-deb --info "$DEB_PATH"
sha256sum "$DEB_PATH"
