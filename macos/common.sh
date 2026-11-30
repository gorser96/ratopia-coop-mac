#!/usr/bin/env bash
# Shared helpers for the Ratopia Co-op macOS scripts.

# Prints the folder that contains Ratopia.app (the folder where BepInEx lives).
# Returns 1 when the game cannot be found.
find_ratopia_game_dir() {
    local home="${HOME:-}"
    local candidates=(
        "$home/Library/Application Support/Steam/steamapps/common/Ratopia"
        "/Applications/Ratopia"
        "$home/Applications/Ratopia"
    )
    local candidate

    for candidate in "${candidates[@]}"; do
        if [ -d "$candidate/Ratopia.app" ]; then
            printf '%s\n' "$candidate"
            return 0
        fi
    done

    # Additional Steam libraries (external drives, custom folders).
    local vdf="$home/Library/Application Support/Steam/steamapps/libraryfolders.vdf"
    if [ -f "$vdf" ]; then
        local lib
        while IFS= read -r lib; do
            if [ -d "$lib/steamapps/common/Ratopia/Ratopia.app" ]; then
                printf '%s\n' "$lib/steamapps/common/Ratopia"
                return 0
            fi
        done < <(sed -n 's/.*"path"[[:space:]]*"\(.*\)".*/\1/p' "$vdf")
    fi

    return 1
}
