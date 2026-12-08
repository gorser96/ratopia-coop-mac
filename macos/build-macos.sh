#!/usr/bin/env bash
#
# Ratopia Co-op Mod - build the plugins on macOS.
#
# BepInEx must already be installed in the game folder (run install-macos.sh
# first) because the projects reference BepInEx/core/BepInEx.dll and the
# game's managed assemblies from the Ratopia.app bundle.
#
# Usage:
#   ./build-macos.sh                       # auto-detect the Steam install
#   ./build-macos.sh "/path/to/Ratopia"    # explicit game folder
#
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd -P)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd -P)"

# shellcheck source=common.sh
. "$SCRIPT_DIR/common.sh"

GAME_DIR="${1:-${RATOPIA_DIR:-}}"
if [ -z "$GAME_DIR" ]; then
    GAME_DIR="$(find_ratopia_game_dir || true)"
fi

if [ -z "$GAME_DIR" ] || [ ! -d "$GAME_DIR/Ratopia.app" ]; then
    printf 'ERROR: Ratopia.app was not found.\nUsage: %s [game-folder]\n' "$0" >&2
    exit 1
fi

GAME_DIR="$(cd "$GAME_DIR" && pwd -P)"

if [ ! -f "$GAME_DIR/BepInEx/core/BepInEx.dll" ]; then
    printf 'ERROR: BepInEx is not installed in %s\n' "$GAME_DIR" >&2
    printf 'Run ./macos/install-macos.sh first, then build again.\n' >&2
    exit 1
fi

if ! command -v dotnet >/dev/null 2>&1; then
    printf 'ERROR: dotnet SDK 6.0+ is required: https://dotnet.microsoft.com/download\n' >&2
    exit 1
fi

export RATOPIA_DIR="$GAME_DIR"

printf 'Building RatopiaUnitBrain...\n'
dotnet build "$REPO_ROOT/unitbrain/RatopiaUnitBrain.csproj" -c Release

printf 'Building RatopiaCoop...\n'
dotnet build "$REPO_ROOT/coop/RatopiaCoop.csproj" -c Release

cat <<EOF

Build complete. Plugins were written to:
  $GAME_DIR/BepInEx/plugins/RatopiaCoop/
  $GAME_DIR/BepInEx/plugins/RatopiaUnitBrain/

Start the game through Steam with the launch option:
  "$GAME_DIR/run_bepinex.sh" %command%
EOF
