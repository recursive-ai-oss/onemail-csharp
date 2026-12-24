#!/usr/bin/env bash
# Puts the files of a check and the scripts into one folder that is copied to the Outlook machine as a whole, with the two commands to run there.
#
#   bash tools/outlook/stage.sh <set dir> <stage dir>
#
# On the Outlook machine, in <stage dir>\t:
#   run.cmd      opens every PST, MSG and OFT of the set and runs the repair tool over the PSTs; results in t\out
#   clean.cmd    after the results are copied back: removes the profile, the work folder and the set
set -euo pipefail
set_dir="$(cd "${1:?set dir}" && pwd)"; stage="${2:?stage dir}"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
rm -rf "$stage"; mkdir -p "$stage/t/set"; stage="$(cd "$stage" && pwd)"
cp "$here"/*.ps1 "$here"/*.psm1 "$here"/*.template "$stage/t/"
(cd "$set_dir" && find . -type f \( -name '*.pst' -o -name '*.msg' -o -name '*.oft' \) | while IFS= read -r f; do mkdir -p "$stage/t/set/$(dirname "$f")"; cp "$f" "$stage/t/set/$f"; done)
printf '%s\n' '{"Set":"{root}\\set","Out":"{root}\\out","Dir":"{root}\\run","ScanSet":"{root}\\set","Sample":25}' > "$stage/t/args.json"
printf '%s\r\n' '@echo off' 'cd /d "%~dp0"' \
  'powershell -NoProfile -ExecutionPolicy Bypass -File Laptop.ps1 -Dir "%CD%\run" -Lock "%USERPROFILE%\oracle.lock" -Script Batch.ps1 -ArgsFile args.json' > "$stage/t/run.cmd"
printf '%s\r\n' '@echo off' 'cd /d "%~dp0"' \
  'powershell -NoProfile -ExecutionPolicy Bypass -File Cleanup.ps1 -Dir "%CD%\run"' \
  'rmdir /s /q set out' > "$stage/t/clean.cmd"
echo "staged $(find "$stage/t/set" -type f | wc -l) files in $stage"
