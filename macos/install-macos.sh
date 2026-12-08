#!/usr/bin/env bash
#
# Ratopia Co-op Mod - macOS installer
#
# Installs BepInEx 5 (macOS universal build) next to Ratopia.app and copies
# the RatopiaCoop + RatopiaUnitBrain plugins into BepInEx/plugins.
#
# Usage:
#   ./install-macos.sh                       # auto-detect the Steam install
#   ./install-macos.sh "/path/to/Ratopia"    # explicit game folder
#   ./install-macos.sh "/path/to/Ratopia" "/path/to/plugins"
#
# The second argument may be either a folder containing RatopiaCoop.dll,
# RatopiaUnitBrain.dll and LiteNetLib.dll (for example the output of
# build-macos.sh or an extracted RatopiaCoop-Plugins-Only archive), or the
# plugins-only .zip itself.
#
set -euo pipefail

REPO="${RATOPIA_COOP_REPO:-kortonit-coop-dev/ratopia-coop}"
BEPINEX_VERSION="${BEPINEX_VERSION:-5.4.23.6}"
if [ "$BEPINEX_VERSION" = "5.4.23.6" ]; then
    BEPINEX_SHA256="${BEPINEX_SHA256:-2e711e21f6570da964fce4654b1976500dbe043f61778bce0008500078564638}"
else
    # Unknown checksum for a custom version; skip verification unless provided.
    BEPINEX_SHA256="${BEPINEX_SHA256:-}"
fi

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd -P)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd -P)"

# shellcheck source=common.sh
. "$SCRIPT_DIR/common.sh"

log()  { printf '%s\n' "$*"; }
warn() { printf 'WARNING: %s\n' "$*" >&2; }
die()  { printf 'ERROR: %s\n' "$*" >&2; exit 1; }

GAME_DIR="${1:-}"
PLUGINS_SRC="${2:-}"

if [ -z "$GAME_DIR" ]; then
    GAME_DIR="$(find_ratopia_game_dir || true)"
fi

if [ -z "$GAME_DIR" ] || [ ! -d "$GAME_DIR/Ratopia.app" ]; then
    cat >&2 <<EOF
Ratopia.app was not found.

Usage:
  $0 [game-folder] [plugins-folder-or-zip]

The game folder is the one that contains Ratopia.app, for example:
  "$HOME/Library/Application Support/Steam/steamapps/common/Ratopia"
EOF
    exit 1
fi

GAME_DIR="$(cd "$GAME_DIR" && pwd -P)"
log "Game folder: $GAME_DIR"

TMP_DIR="$(mktemp -d "${TMPDIR:-/tmp}/ratopia-coop-install.XXXXXX")"
cleanup() { rm -rf "$TMP_DIR"; }
trap cleanup EXIT INT TERM

# ---------------------------------------------------------------------------
# 1. BepInEx (macOS universal: native Apple Silicon + Intel)
# ---------------------------------------------------------------------------
BEPINEX_URL="https://github.com/BepInEx/BepInEx/releases/download/v${BEPINEX_VERSION}/BepInEx_macos_universal_${BEPINEX_VERSION}.zip"
BEPINEX_ZIP="$TMP_DIR/bepinex.zip"
BEPINEX_EXTRACTED="$TMP_DIR/bepinex"

log "Downloading BepInEx ${BEPINEX_VERSION} (macOS universal)..."
curl -fL --retry 3 --connect-timeout 20 -o "$BEPINEX_ZIP" "$BEPINEX_URL" \
    || die "Could not download BepInEx. Check your internet connection or install BepInEx manually."

if [ -n "$BEPINEX_SHA256" ] && command -v shasum >/dev/null 2>&1; then
    ACTUAL_SHA256="$(shasum -a 256 "$BEPINEX_ZIP" | awk '{print $1}')"
    if [ "$ACTUAL_SHA256" != "$BEPINEX_SHA256" ]; then
        die "BepInEx archive checksum mismatch (expected $BEPINEX_SHA256, got $ACTUAL_SHA256)."
    fi
fi

mkdir -p "$BEPINEX_EXTRACTED"
unzip -q "$BEPINEX_ZIP" -d "$BEPINEX_EXTRACTED"
[ -d "$BEPINEX_EXTRACTED/BepInEx" ] || die "Unexpected BepInEx archive layout."
[ -f "$BEPINEX_EXTRACTED/libdoorstop.dylib" ] || die "libdoorstop.dylib is missing from the BepInEx archive."

log "Installing BepInEx core..."
mkdir -p "$GAME_DIR/BepInEx"
cp -R "$BEPINEX_EXTRACTED/BepInEx/." "$GAME_DIR/BepInEx/"
cp -f "$BEPINEX_EXTRACTED/libdoorstop.dylib" "$GAME_DIR/"
cp -f "$BEPINEX_EXTRACTED/run_bepinex.sh" "$GAME_DIR/"
if [ -f "$BEPINEX_EXTRACTED/.doorstop_version" ]; then
    cp -f "$BEPINEX_EXTRACTED/.doorstop_version" "$GAME_DIR/"
fi

RUN_SCRIPT="$GAME_DIR/run_bepinex.sh"
if grep -q '^executable_name=' "$RUN_SCRIPT"; then
    if sed --version >/dev/null 2>&1; then
        sed -i 's|^executable_name=.*|executable_name="Ratopia.app"|' "$RUN_SCRIPT"
    else
        sed -i '' 's|^executable_name=.*|executable_name="Ratopia.app"|' "$RUN_SCRIPT"
    fi
else
    die "Could not configure run_bepinex.sh (executable_name line not found)."
fi
chmod +x "$RUN_SCRIPT"

# ---------------------------------------------------------------------------
# 2. Mod plugins
# ---------------------------------------------------------------------------
resolve_plugins_dir() {
    if [ -n "$PLUGINS_SRC" ]; then
        if [ -d "$PLUGINS_SRC" ]; then
            printf '%s\n' "$PLUGINS_SRC"
            return 0
        fi
        if [ -f "$PLUGINS_SRC" ]; then
            local dest="$TMP_DIR/plugins"
            mkdir -p "$dest"
            unzip -q "$PLUGINS_SRC" -d "$dest"
            printf '%s\n' "$dest"
            return 0
        fi
        warn "Plugins path not found: $PLUGINS_SRC"
        return 1
    fi

    # Local build output (Windows-style checkout).
    if [ -d "$REPO_ROOT/Ratopia/BepInEx/plugins/RatopiaCoop" ] &&
       [ -d "$REPO_ROOT/Ratopia/BepInEx/plugins/RatopiaUnitBrain" ]; then
        printf '%s\n' "$REPO_ROOT/Ratopia/BepInEx/plugins"
        return 0
    fi

    # Download the platform-independent plugins-only release.
    local api="https://api.github.com/repos/$REPO/releases/latest"
    local json="$TMP_DIR/release.json"
    if curl -fsSL --connect-timeout 20 "$api" -o "$json"; then
        local url
        url="$(sed -n 's/.*"browser_download_url"[[:space:]]*:[[:space:]]*"\([^"]*RatopiaCoop-Plugins-Only[^"]*\.zip\)".*/\1/p' "$json" | sed -n '1p')"
        if [ -n "$url" ]; then
            # stdout is captured by the caller; progress messages go to stderr.
            log "Downloading mod plugins: $url" >&2
            local zip="$TMP_DIR/plugins.zip"
            local dest="$TMP_DIR/plugins"
            curl -fL --retry 3 --connect-timeout 20 -o "$zip" "$url"
            mkdir -p "$dest"
            unzip -q "$zip" -d "$dest"
            printf '%s\n' "$dest"
            return 0
        fi
    fi

    return 1
}

PLUGINS_ALREADY_INSTALLED=0
if [ -z "$PLUGINS_SRC" ] &&
   [ -f "$GAME_DIR/BepInEx/plugins/RatopiaCoop/RatopiaCoop.dll" ] &&
   [ -f "$GAME_DIR/BepInEx/plugins/RatopiaCoop/LiteNetLib.dll" ] &&
   [ -f "$GAME_DIR/BepInEx/plugins/RatopiaUnitBrain/RatopiaUnitBrain.dll" ]; then
    PLUGINS_ALREADY_INSTALLED=1
fi

if [ "$PLUGINS_ALREADY_INSTALLED" -eq 1 ]; then
    log "Existing mod plugins found in the game folder; keeping them."
else
    PLUGINS_DIR="$(resolve_plugins_dir || true)"
    if [ -z "$PLUGINS_DIR" ]; then
        cat >&2 <<EOF
Could not find the mod plugins.

Build them first on macOS:
  ./macos/build-macos.sh
or pass an extracted plugins folder / plugins-only zip explicitly:
  $0 "$GAME_DIR" "/path/to/plugins"
EOF
        exit 1
    fi

    COOP_DLL="$(find "$PLUGINS_DIR" -type f -name 'RatopiaCoop.dll' | sed -n '1p')"
    UNIT_DLL="$(find "$PLUGINS_DIR" -type f -name 'RatopiaUnitBrain.dll' | sed -n '1p')"
    LITENET_DLL="$(find "$PLUGINS_DIR" -type f -name 'LiteNetLib.dll' | sed -n '1p')"

    [ -n "$COOP_DLL" ] || die "RatopiaCoop.dll was not found in $PLUGINS_DIR"
    [ -n "$UNIT_DLL" ] || die "RatopiaUnitBrain.dll was not found in $PLUGINS_DIR"
    [ -n "$LITENET_DLL" ] || die "LiteNetLib.dll was not found in $PLUGINS_DIR"

    log "Installing mod plugins..."
    mkdir -p "$GAME_DIR/BepInEx/plugins/RatopiaCoop" "$GAME_DIR/BepInEx/plugins/RatopiaUnitBrain"
    cp -f "$COOP_DLL" "$GAME_DIR/BepInEx/plugins/RatopiaCoop/"
    cp -f "$LITENET_DLL" "$GAME_DIR/BepInEx/plugins/RatopiaCoop/"
    cp -f "$UNIT_DLL" "$GAME_DIR/BepInEx/plugins/RatopiaUnitBrain/"
fi

# ---------------------------------------------------------------------------
# 3. Gatekeeper quarantine
# ---------------------------------------------------------------------------
if command -v xattr >/dev/null 2>&1; then
    xattr -dr com.apple.quarantine "$GAME_DIR/BepInEx" 2>/dev/null || true
    xattr -d com.apple.quarantine "$GAME_DIR/libdoorstop.dylib" 2>/dev/null || true
    xattr -d com.apple.quarantine "$GAME_DIR/run_bepinex.sh" 2>/dev/null || true
fi

# ---------------------------------------------------------------------------
# 4. Done
# ---------------------------------------------------------------------------
cat <<EOF

==============================================================================
 Ratopia Co-op Mod is installed for macOS.
==============================================================================

Steam launch options (Ratopia -> Properties -> Launch Options):

  "$RUN_SCRIPT" %command%

Then launch Ratopia from Steam.

Notes:
  * The first launch may ask for Local Network access - allow it (LAN discovery
    and UDP port 7777 need it).
  * Hotkeys: Fn+F9 or Ctrl/Cmd+Shift+M. The on-screen banner is also clickable.
  * Logs: $GAME_DIR/BepInEx/LogOutput.log
  * Uninstall: $SCRIPT_DIR/uninstall-macos.sh

==============================================================================
EOF
