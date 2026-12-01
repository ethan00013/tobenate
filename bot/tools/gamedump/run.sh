#!/usr/bin/env bash
# compiles and runs GameDump against the 26.3 server jar + libraries, writes data/game.json,
# then extracts recipes / tags / loot tables from the jar into data/recipes.json, data/tags.json, data/loot.json.
# usage (from bot/):  bash tools/gamedump/run.sh [path/to/server-folder-with-versions-and-libraries]
set -euo pipefail
here="$(cd "$(dirname "$0")" && (pwd -W 2>/dev/null || pwd))"
bot="$(cd "$here/../.." && (pwd -W 2>/dev/null || pwd))"
server="${1:-$bot/../work/testserver}"
server="$(cd "$server" && (pwd -W 2>/dev/null || pwd))"
jar="$server/versions/26.3/server-26.3.jar"
sep=":"; case "$(uname -s)" in MINGW*|MSYS*|CYGWIN*) sep=";";; esac
cp="$jar"
while IFS= read -r f; do cp="$cp$sep$f"; done < <(find "$server/libraries" -name '*.jar')
mkdir -p "$here/out"
javac -nowarn -cp "$cp" -d "$here/out" "$here/GameDump.java"
(cd "$here" && java -cp "$here/out$sep$cp" GameDump "$bot/data/game.json")
python -I "$here/extract_data.py" "$jar" "$bot/data"
