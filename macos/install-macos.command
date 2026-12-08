#!/bin/bash
# Double-clickable wrapper for install-macos.sh on macOS.
# If double-clicking does nothing, run:
#   chmod +x "install-macos.command" "install-macos.sh"

cd "$(dirname "$0")" || exit 1

./install-macos.sh "$@"
status=$?

printf '\nPress Enter to close...'
read -r _
exit "$status"
