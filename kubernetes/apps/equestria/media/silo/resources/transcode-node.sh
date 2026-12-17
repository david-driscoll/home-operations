#!/bin/sh
# Entrypoint for the silo-transcode StatefulSet (../helmrelease.yaml).
#
# Silo issues one key PER transcode node (Admin > Playback > Nodes), and both
# pods share one Secret. Each pod picks its own key by StatefulSet ordinal:
# silo-transcode-0 reads node-key-0, silo-transcode-1 reads node-key-1.
set -eu

# SILO_NODE_NAME is the pod name (metadata.name, set in ../helmrelease.yaml).
ordinal="${SILO_NODE_NAME##*-}"
key_file="/run/secrets/silo-node/node-key-${ordinal}"

if [ ! -s "${key_file}" ]; then
  echo "transcode-node: no key at ${key_file}; issue one in Admin > Playback > Nodes" >&2
  exit 1
fi

SILO_NODE_KEY="$(cat "${key_file}")"
export SILO_NODE_KEY

exec silo "$@"
