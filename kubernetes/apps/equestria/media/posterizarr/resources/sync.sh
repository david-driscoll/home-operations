#!/bin/sh
# Push the Jellyfin run's artwork to each secondary server in turn.
#
# Each pass starts from a fresh copy of the primary's /config (overlays, fonts,
# config.json) in this pod's own emptyDir at /config, rewritten by
# seed-config.py to enable only that server, then runs Posterizarr once with
# the Web UI off. The primary's database/ and Logs/ are not copied: this run
# keeps its own, so it never touches the live UI's SQLite files.
set -u

status=0
for server in ${SYNC_TARGETS}; do
  echo "=== posterizarr sync -> ${server}"
  find /config -mindepth 1 -maxdepth 1 -exec rm -rf {} +
  cp -a /primary-config/. /config/
  rm -rf /config/database /config/Logs /config/temp
  rm -f /config/*.Running

  if ! python3 /scripts/seed-config.py "${server}" /config/config.json; then
    status=1
    continue
  fi
  if ! /app/start.sh --run; then
    echo "=== posterizarr sync -> ${server} FAILED"
    status=1
  fi
done
exit "${status}"
