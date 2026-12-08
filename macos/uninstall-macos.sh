#!/usr/bin/env bash
#
# Ratopia Co-op Mod - uninstall BepInEx and the mod from a macOS game folder.
#
# Usage:
#   ./uninstall-macos.sh                    # auto-detect the Steam install
#   ./uninstall-macos.sh "/path/to/Ratopia"
#
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd -P)"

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

printf 'This will remove BepInEx and the mod from:\n  %s\n\n' "$GAME_DIR"
printf 'The game itself and your saves are not touched.\n'
printf 'Continue? [y/N] '
read -r answer
case "$answer" in
    [yY]*) ;;
    *) printf 'Cancelled.\n'; exit 0 ;;
esac

rm -rf "$GAME_DIR/BepInEx"
rm -f "$GAME_DIR/libdoorstop.dylib" "$GAME_DIR/run_bepinex.sh" "$GAME_DIR/.doorstop_version"

cat <<EOF

Removed. Clear the Steam launch option for Ratopia if you set one:
  Steam -> Ratopia -> Properties -> Launch Options

EOF
