#!/usr/bin/env bash
# Lists the string literals with Cyrillic in the C# code of src/PocketMusic, src/PocketMusic.Android and src/PocketMusic.Core,
# marked «interface» or «not interface». Files listed in ui-literal-exceptions.txt (path<TAB>reason) are «not interface»:
# transliteration and parsing tokens, the Russian formatter, diagnostics markers, debug data. Every other literal is «interface»
# and must move to the resources. The last line counts both; InterfaceTextTests fails when «interface» > 0.
# Usage: scripts/list-ui-literals.sh [--summary]
set -euo pipefail
exec python3 -B "$(dirname "$0")/list_ui_literals.py" "$@"
