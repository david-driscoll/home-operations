#!/bin/sh
# Entrypoint of technitium-ts: start containerboot, and advertise the services
# in TS_SERVE_CONFIG once it has loaded them.
#
# WHY. containerboot withdraws its services on a graceful stop and is meant to
# advertise them again on start. In v1.106.6 it does not, when they come from
# TS_SERVE_CONFIG: it empties the serve config, runs its advertise step against
# that empty config, then applies the file and skips the step
# (cmd/containerboot/serve.go, watchServeConfigChanges). Nothing repeats it
# until the node itself changes. So after a clean restart svc:dns-primary has
# its handlers but no host, and every writer that uses the VIP fails.
#
# It has to be the entrypoint: init.sh and compose hooks run on a deploy, not
# when dockerd restarts the container at boot.
#
# Once per start, not a loop. A loop would advertise again during the 20 s
# containerboot waits after withdrawing the service on its way down.
#
# NOTE FOR EDITORS: DockgeLxc substitutes its variables in this file too, and a
# change here does not recreate the container. It applies on the next start.
set -u

advertise_services() {
  services=$(grep -o '"svc:[a-z0-9-]*"' "$TS_SERVE_CONFIG" 2>/dev/null | tr -d '"' | sort -u)
  # `{}`: this host serves nothing.
  [ -n "$services" ] || return 0

  for service in $services; do
    tries=0
    # The service shows up here only after containerboot has applied the file,
    # which is after login. Advertising also needs tailscaled to be answering.
    until tailscale serve status --json 2>/dev/null | grep -q "\"$service\"" &&
      tailscale serve advertise "$service"; do
      tries=$((tries + 1))
      if [ "$tries" -ge "${ADVERTISE_TRIES:-180}" ]; then
        echo "ts-entrypoint: ERROR: gave up advertising $service; run: tailscale serve advertise $service" >&2
        continue 2
      fi
      sleep "${ADVERTISE_INTERVAL:-5}"
    done
    echo "ts-entrypoint: advertised $service"
  done
}

advertise_services &

# exec keeps containerboot as PID 1, so it still gets SIGTERM and withdraws the
# services on a graceful stop.
exec "${CONTAINERBOOT:-/usr/local/bin/containerboot}"
