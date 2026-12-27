# shellcheck shell=sh
# Mounted at /etc/profile.d/paseo-path.sh (../helmrelease.yaml). Debian's
# /etc/profile sets PATH outright, so a login shell (`bash -l`, and every SSH
# session) lost the mise shims: `gh: command not found`, claude and kubectl
# too. /etc/profile sources this directory last, so put the container's own
# PATH back.
if [ -n "${PASEO_PATH:-}" ]; then
  export PATH="$PASEO_PATH"
fi
