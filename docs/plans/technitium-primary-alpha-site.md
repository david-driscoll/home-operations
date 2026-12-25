# Plan: make Alpha Site the Technitium cluster primary

Status: **draft, not started** (2026-12-25)

Decided 2026-12-25: Celestia re-joins as a secondary after the promote, so it remains the
rollback target.

Today `dns-celestia` is the primary of the Technitium cluster. Luna, Skystar, Alpha Site
and equestria are secondaries. The goal is to promote `dns-alpha-site`, the node on the
Raspberry Pi 4 Dockge LXC at 10.10.10.9, to primary, and to keep Celestia as a secondary.

## What "primary" is load-bearing for

Every secondary answers queries on its own, so moving the primary doesn't change what
clients resolve. It does change **where writes go**, and several writers name Celestia
directly:

| Writer / dependency | Where it names the primary | Change |
| --- | --- | --- |
| Pulumi `technitiumProvider` (every stack's `StandardDns`, `stacks/unifi-network` zones, settings, MCP token) | `components/globals.ts:138`, `https://dns-celestia.<tailnet>:53443` | point at `dns-alpha-site` |
| TLS server name for that provider + query-logs-sync `TECHNITIUM_HOST` | OpenBao `apps/technitium/api-key` → `hostname` (`celestia.dns.<root domain>:53443`) | hand-edit to `alpha-site.dns.<root domain>:53443` |
| The eager ping in `GlobalResources`: the primary's egress Service is bootstrap-critical | `kubernetes/apps/tailscale-system/services/bootstrap.yaml` (`dns-celestia`), `carvedOutServices` in `stacks/unifi-network/tailnet-egress.ts:227` | carve out `dns-alpha-site` as well |
| external-dns RFC2136 updates + TSIG AXFR | `kubernetes/apps/network/external-dns/technitium/helmrelease.yaml:71` | `--rfc2136-host=dns-alpha-site.tailscale-system.svc.cluster.local` |
| Comments that say "the primary, dns-celestia" | `agent-tools-servers/technitium.yaml`, `query-logs-sync.yaml`, `technitium-mcp-token.ts`, `docs/codebase/DOCKER.md`, `docker/_common/technitium/.env`, both carve-out headers | reword |

These already work against any node and don't change: the MCP token (API tokens sync
cluster-wide), the 53443 ACL grant (`technitiumManagement`, applies to every `dns-*`
device), the zone's `allowTransfers` (`100.64.0.0/10` covers Alpha Site's tailnet IP), and
Alpha Site's Let's Encrypt certificate (it already serves `alpha-site.dns.<root domain>:53443`).

## What Technitium does on promote (from APIDOCS.md and the Nov 2025 clustering post)

- On the target secondary: `POST /api/admin/cluster/secondary/promote`, **without**
  `forceDeletePrimary`. It resyncs the full config from the live primary, deletes the old
  primary from the cluster and upgrades itself. Secondaries get the new primary's details via
  `secondary/notify`. A secondary that misses it can be fixed with
  `/api/admin/cluster/secondary/updatePrimary`.
- The old primary is **removed, not demoted**. It drops its cluster config and keeps its zones.
  To make it a secondary again, run `POST /api/admin/cluster/initJoin` on it. That
  **overwrites its Allowed, Blocked, Apps, Settings and Administration sections**. This is
  fine here, because all of those are synced from the primary anyway.
- Users, groups, permissions, API tokens, apps and their config, block/allow lists and
  `tsigKeys` sync across the cluster, so the Pulumi, external-dns and MCP credentials keep working.
- **The docs don't cover these points, so check them live:** whether per-zone options
  survive conversion on the promoted node (here: the hand-set *override catalog zone
  transfer* flag on the `<root domain>` forwarder zone, its `allowTransfers` and TSIG key
  names), what happens to the cluster zone's TLSA records, and whether the removed old
  primary's leftover local zones block its re-join.

## Phases

### 0. Pre-checks (no changes)

1. Every node is on the same server version. Dockge nodes pin `technitium/dns-server:15.6.2`.
   Check that the equestria HelmRelease matches, and confirm with `GET /api/admin/cluster/state` on each node
   using an admin token. The MCP token is denied `cluster/state`.
2. Every secondary is Connected and has fetched config recently (`technitium_audit_cluster`
   with an admin-capable server entry, or the UI).
3. Alpha Site has headroom for the extra work (config serving, NOTIFY fan-out, RFC2136, every
   Pulumi refresh): check the `alpha-site-dockge` LXC's CPU and memory in Prometheus over a week.
4. Back up the Celestia **and** Alpha Site configs (Settings → Backup, or
   `/api/settings/backup`), and record the `<root domain>` zone's Zone Options on Celestia
   (transfer override, allow list, TSIG names, record count) so they can be compared after the move.

### 1. PR A: carve `dns-alpha-site` out of the generated egress set (no behavior change)

The primary's egress Service must not be Pulumi-owned (see the `bootstrap.yaml` header for
the 2026-08-29 deadlock). Order matters, because pulumi-kubernetes refuses to create an
object that exists and would delete one it forgets:

1. **By hand:** `pulumi state delete` the generated `dns-alpha-site` Service URN in
   `unifi-network`. Pulumi forgets it, and the object keeps running.
2. **PR:** add `"dns-alpha-site"` to `carvedOutServices`, add a hand-written `dns-alpha-site`
   Service to `bootstrap.yaml` with the same ports as `defaultPorts.dns`, and move its probes
   (udp/tcp/dot/doh + alert rule) next to it, mirroring the `dns-celestia` block. Flux
   adopts the live object with server-side apply.
3. Leave `dns-celestia` in `bootstrap.yaml`. It is the rollback path.

### 2. Cutover (manual, short window)

1. **Freeze writers:** suspend the Pulumi operator Stacks and scale
   `external-dns-technitium` to 0. While writes are frozen, Celestia's copy can't diverge
   during the minutes it is outside the cluster.
2. On Alpha Site: `POST https://alpha-site.dns.<root domain>:53443/api/admin/cluster/secondary/promote`
   (admin token, `forceDeletePrimary` unset).
3. Verify on Alpha Site: `cluster/state` lists Luna, Skystar and equestria as Connected and
   Celestia gone. The `<root domain>` zone is a local Forwarder zone with the same record count,
   and its Zone Options match the phase 0 snapshot. **Re-set the transfer override by hand
   if it was lost.** Without it, external-dns AXFR is REFUSED.
4. On any secondary that still names Celestia: `secondary/updatePrimary`.
5. **Re-join Celestia** as a secondary: `initJoin` against Alpha Site. If the join refuses
   because Celestia still holds local copies of the catalog zones, delete those copies
   first (they are in the phase 0 backup), then join again.
6. Spot-check resolution against every node: `dig @<node> home-assistant.<root domain>`.

### 3. PR B: repoint the writers (merge right after the cutover)

1. **By hand, together with the merge:** OpenBao `apps/technitium/api-key` `hostname` →
   `alpha-site.dns.<root domain>:53443`.
2. `components/globals.ts`: `technitiumServerUrl` → `dns-alpha-site`. Better, read the node
   from one constant (for example `Technitium.primaryNode` in `components/constants.ts`) so
   the next move is a one-line change.
3. external-dns: `--rfc2136-host=dns-alpha-site.tailscale-system.svc.cluster.local`.
4. Reword every comment in the table above.
5. **Gate:** `pulumi preview` on `unifi-network` and one `StandardDns` stack. Expect a
   provider-config diff and **zero replaces**. The `<root domain>` zone is `protect`ed, so a
   replace fails loudly instead of silently, but stop if one appears.
6. Unfreeze: resume the Stacks, scale external-dns back up, and confirm its log shows a
   clean sync (no `bad xfr rcode`). Confirm that a query-logs-sync run succeeds.

### 4. After a week

- Celestia stays carved out in `bootstrap.yaml` while it remains the rollback target. Returning it to the
  generated set later needs the same state dance in reverse. Leaving it hand-maintained costs nothing.
- Update `docs/codebase/DOCKER.md` and `bootstrap/RUNBOOK.md` with "the primary is
  Alpha Site, and this is how to promote another node".

## Rollback

Rollback is the same procedure in reverse: freeze writers, `secondary/promote` on Celestia,
re-join Alpha Site, revert PR B and the OpenBao hostname. PR A can stay.

## Risks and open questions

- **Single PoE switch.** The Pi's uptime depends on the switch that powers it. A primary
  outage doesn't stop DNS answers, but it fails **every** Pulumi stack (the eager ping in
  `GlobalResources`) and stalls external-dns until the primary returns or another node is
  force-promoted. Celestia carries the same risk today. The move makes sense only if Alpha
  Site is more available than Celestia, as `08-test-target-redesignation.md` argues for the IdP.
- **Load concentration.** Alpha Site already runs authentik, `bao-transit`, the authentik PG
  standby and the VIP. Phase 0.3 decides whether the Pi has headroom.
- Undocumented promote behavior (zone options, TLSA, re-join conflicts) is checked live in
  steps 2.3 and 2.5. Nothing here has been rehearsed. A dry run would need a throwaway
  two-node cluster, which the estate doesn't have.
