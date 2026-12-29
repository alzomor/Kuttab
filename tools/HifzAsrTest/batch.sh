#!/usr/bin/env bash
# batch.sh [hours]  Runs the next batch in the background (continues where the last one stopped), then scores it.
set -euo pipefail
cd "$(dirname "$0")"
DATA="${HIFZ_ASR_DATA:-$(dirname "$0")/../../kuttab-asr-data}"; mkdir -p "$DATA"; H="${1:-4}"
if ! flock -n "$DATA/batch.lock" true; then echo "A batch is already running: tail -f $DATA/batch.log"; exit 1; fi
INHIBIT=(); command -v systemd-inhibit >/dev/null && INHIBIT=(systemd-inhibit --what=sleep:idle --who=HifzAsrTest --why="recognition batch")
setsid nohup flock -n "$DATA/batch.lock" "${INHIBIT[@]}" bash -c "python3 asrtest.py run --name results --hours $H --log-every 200; ./score.sh results" >>"$DATA/batch.log" 2>&1 </dev/null &
echo "Started a $H hour batch. Progress: tail -f $DATA/batch.log"
