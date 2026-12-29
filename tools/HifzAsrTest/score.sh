#!/usr/bin/env bash
# score.sh [name...]  Scores recorded runs with the app's current matching code. No emulator needed.
set -euo pipefail
cd "$(dirname "$0")"
DATA="${HIFZ_ASR_DATA:-$(dirname "$0")/../../kuttab-asr-data}"; NAMES=("${@:-results}")
FILES=(); for n in "${NAMES[@]}"; do FILES+=("$DATA/$n.jsonl"); done
python3 scorer/extract.py
VER="$(git rev-parse --short HEAD)$(git diff --quiet HEAD -- ../../Kuttab.Android/HifzActivity.cs ../../Kuttab.Core/Services || echo ' + uncommitted changes')"
dotnet build scorer -c Release -v q --nologo 2>&1 | grep -E "error|rror\(s\)" | sort -u | grep -v " 0 Error" || true
dotnet scorer/bin/Release/net10.0/scorer.dll "$DATA/report-${NAMES[0]}" ../../Kuttab.Android/Assets/quran-uthmani.txt "$VER" "${FILES[@]}"
