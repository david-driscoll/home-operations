#!/bin/bash
set -euo pipefail

# Install technitium-ts's tailscale serve config, and take svc:dns-primary off
# this host when it is no longer the one serving it.
#
# WHY NOT LET PULUMI WRITE serve/serve.json DIRECTLY. containerboot watches the
# directory TS_SERVE_CONFIG lives in (fsnotify) and re-reads the file on every
# change. Pulumi's file copy (remote.CopyToRemote, components/helpers.ts)
# truncates the target and writes it in place, so a read can land on a
# half-written file -- and containerboot exits on bad JSON. Technitium shares
# technitium-ts's network namespace, so that exit takes DNS on this host with
# it. Pulumi therefore writes ./serve-config.tmpl, OUTSIDE the watched
# directory, and this script renames a finished copy into ./serve. A rename is
# atomic: containerboot sees the old file or the new one, never a torn one.
#
# WHY THE DRAIN. Writing `{}` removes the handlers but leaves the service in the
# node's AdvertiseServices pref, so control can keep routing svc:dns-primary to
# a host that no longer answers on it. `tailscale serve drain` removes the
# advertisement. See docs/plans/technitium-primary-alpha-site.md.
#
# DockgeLxc runs this before `docker compose up -d` on EVERY `pulumi up`
# (components/DockgeLxc.ts, the `-init` remote.Command), so everything here is
# a no-op when nothing changed.

src=serve-config.tmpl
dir=serve
dst=$dir/serve.json
service=svc:dns-primary
container=technitium-ts

# The substitution comes from DockgeLxc and has a default on every host, so
# these only fire if that wiring breaks. Refusing here fails the run before
# compose, with the running containers untouched; installing it would not.
if [ ! -s "$src" ]; then
  echo "init.sh: $src is empty; refusing to install it (containerboot would keep its old config)" >&2
  exit 1
fi
# shellcheck disable=SC2016 # a literal ${, on purpose
if grep -q '\${' "$src"; then
  echo "init.sh: $src still holds an unsubstituted variable; refusing to install it" >&2
  exit 1
fi

mkdir -p "$dir"
if [ -f "$dst" ] && cmp -s "$src" "$dst"; then
  echo "technitium: serve config unchanged"
else
  tmp=$(mktemp "$dir/.serve.json.XXXXXX")
  cp "$src" "$tmp"
  chmod 644 "$tmp"
  mv -f "$tmp" "$dst"
  echo "technitium: serve config installed"
fi

if ! grep -q "\"$service\"" "$dst" &&
  [ "$(docker inspect -f '{{.State.Running}}' "$container" 2>/dev/null || true)" = "true" ] &&
  grep -q "\"$service\"" <<<"$(docker exec "$container" tailscale debug prefs 2>/dev/null || true)"; then
  echo "technitium: $service is still advertised here; draining it"
  # Not fatal: this host is not the primary, so a failed drain leaves a stale
  # advertisement to clear by hand, not a DNS outage.
  docker exec "$container" tailscale serve drain "$service" || echo "technitium: WARNING drain of $service failed; clear it by hand" >&2
fi
