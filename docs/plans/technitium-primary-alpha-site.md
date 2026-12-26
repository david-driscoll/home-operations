# Plan: make Alpha Site the Technitium cluster primary

Status: **cutover in progress, 2026-12-25**. Decisions settled in a grilling round the same day;
what the rollout changed is under [As run](#as-run-2026-12-25).

Today `dns-celestia` is the primary of the Technitium cluster. Luna, Skystar, Alpha Site
and equestria are secondaries. The goal is to promote `dns-alpha-site`, the node on the
Raspberry Pi 4 Dockge LXC at 10.10.10.9, to primary, and to put a stable alias,
`svc:dns-primary`, in front of whichever node is primary, so later moves don't touch the writers.

## Decisions

| # | Decision | Choice |
| --- | --- | --- |
| Why | Motive | **Low-power resilience.** external-dns updates and cluster config sync keep working while Celestia is shed. Both hosts are on battery (20-low-power-tier.md check 9, §7) |
| Scope | Pulumi while Celestia is down | Out of scope. Pulumi state is reached through Celestia's Garage (24-power-states.md §1). Moving it is a **separate follow-up plan** |
| Celestia | After the promote | Re-joins as a **secondary** and is the rollback target |
| Fail-hard | The eager provider ping in `GlobalResources` | **Kept.** A primary outage still fails every stack. Only the node behind it changes |
| Alias | How writers name the primary | **Tailscale VIP `svc:dns-primary`** |
| Advertiser | Which tailscaled advertises the VIP | The **`technitium-ts` sidecar**, from `TS_SERVE_CONFIG`. containerboot auto-advertises every service in that file (on by default). No Pulumi command owns it |
| TLS | Admin API through the VIP | tailscale serve **terminates HTTPS on 53443** with the `dns-primary.<tailnet>` cert. 53 is plain TCP |
| Selector | Where git says "this node is primary" | The existing, currently unused **`DNS_CLUSTER_IS_PRIMARY`** variable. It picks the **contents** of one serve file at a fixed path: the service on the primary, `{}` everywhere else. The path never changes, so a move never recreates the sidecar |
| VIP owner | The `tailscale.Service` object | `stacks/unifi-network`, `protect` + `retainOnDelete` |
| Order | When writers move | **Alias first**, while Celestia is still primary (a no-op), then the cutover |
| Freeze | Writes during the cutover | Suspend the Pulumi operator Stacks **and** scale external-dns to 0 |
| Move | How the advertiser moves in the window | **By hand** in the serve files: on Alpha Site first, then `{}` **and** `tailscale serve drain` on Celestia. Writes are frozen, so both nodes advertising for a moment is harmless. Git follows |
| Health gate | Before the cutover | Alpha Site's exporters fixed, the full swap explained, about a week of history |
| Memory | Pi memory cgroup | **Enable it in the cutover window**: reboot first, promote only once the Pi comes back healthy |
| Docker | Alpha Site runs Docker 29.0.2, Celestia 29.6.1 | **Upgrade Alpha Site to 29.6.1 in the cutover window**, before the cgroup reboot, so the Pi restarts its containers once |
| Limits | Compose `mem_limit` in the window | technitium `2g` (Celestia's 7-day peak as primary). authentik server and worker at **1.5× peak RSS** sampled from `/proc` in phase 0 |
| Carve-outs | Bootstrap-critical egress | Only `dns-primary` is hand-maintained. No `dns-alpha-site` carve-out. `dns-celestia` returns to the generated set a week after the cutover |
| Fleet restart | Adding `TS_SERVE_CONFIG` to `_common` | One daytime home-stack run, then a per-host check |
| Rehearsal | Before the cutover | **None.** Rollback is promote-back |
| Timing | Cutover window | Daytime, **after the milky-way → twilight-sparkle move** has run clean for a few days |
| Acceptance | Proving the motive | A Celestia-off check is **added to the Battery Stage 4 rehearsal** in `20-low-power-tier.md` |

## Facts this rests on (gathered 2026-12-25)

- **Headroom.** Thanos keeps data only from 2026-12-15, so these figures cover about 10 days.
  - Alpha Site LXC CPU: 17 % average and 70 % peak of 4 cores.
  - Alpha Site technitium as a secondary: 0.055 cores average and 720 MB RSS.
  - Celestia's technitium as primary: 0.028 cores average with spikes to 1.1 cores, and a 1.5 GB working set peaking at 2.0 GB.
  - Alpha Site has 3.26 GB free memory, but its 512 MiB swap is **full**.
  - No memory limit is enforced on the Pi. Its kernel has no memory cgroup controller (`cpuset cpu io pids`).
  - Alpha Site's node-exporter and pve-exporter have been `up=0` for the whole retained window.
- **Uptime.** The Pi has been up since 2026-07-24, about 155 days. Celestia rebooted on 2026-12-04.
  - DNS probe success, Alpha Site vs Celestia: 99.6–99.7 % against 99.2–99.5 %.
  - The failures are single blips, mostly on both nodes at once.
- **Versions.** Every node runs Technitium 15.6.2.
- **external-dns uses TCP.** Its RFC2136 client sets `c.Net = "tcp"` (`provider/rfc2136/rfc2136.go`, `makeClient`) for both updates and AXFR.
  - `tailscale serve` has TCP modes only, so a VIP carries everything the writers use: 53/tcp and 53443/tcp.
- **ACLs.** `tag:dns` is already an auto-approver for exported services (`acl-manager.ts:174-176`).
  - `tag:management → tag:dns:53443` and the `ports.dns` grants already cover a VIP tagged `tag:dns`. A VIP is matched by its own tags (`tailnet-egress.ts:236-239`).
- **`DNS_CLUSTER_IS_PRIMARY`.** It is set `true` for Celestia (`stacks/home/index.ts:320`), but **nothing reads it**, and Alpha Site's variables (`:323-326`) don't set it.
  - `deployStacks` doesn't default variables, so Alpha Site must get `false` before any file uses it.
- **containerboot** (tailscale v1.106.6 source, `cmd/containerboot/`):
  - It reads `TS_SERVE_CONFIG` straight into `ipn.ServeConfig`, `Services` included (`serve.go:183-205`). It **auto-advertises** every service in that config (`TS_EXPERIMENTAL_SERVICE_AUTO_ADVERTISEMENT`, default `true`, `main.go:181-183`). The advertising that takes effect runs on each netmap notify (`main.go:1004-1015`).
    - **Correction (2026-12-26):** not after a restart. That step runs while the config is still
      empty, and applying the file then skips it (`serve.go`, `watchServeConfigChanges`), so a
      clean restart leaves the service unadvertised.
      `docker/_common/technitium/ts-entrypoint.sh` advertises it on every start.
  - It watches the file's **parent directory** (fsnotify, with a 5 s ticker fallback, `serve.go:43-55`) and re-applies the config when it changes.
  - An empty or missing file is **skipped**: nothing changes (`serve.go:90-94`). Writing `{}` removes the handlers but **leaves the `AdvertiseServices` pref set** (`serve.go:133-135`). Only a graceful stop, or `tailscale serve drain|clear svc:<name>`, un-advertises the service.
  - `${TS_CERT_DOMAIN}` expands to the **node's** own name, not the service's (`main.go:945-957`). A service's Web key must be the literal `dns-primary.<tailnet>:53443`.
  - Bad JSON, or changing a port's serve type in place (e.g. 53443 from TCP forward to HTTPS), ends in `log.Fatalf`, which skips the graceful un-advertise (`serve.go:86-103`; `ipnlocal/serve.go:2047-2058`).
  - Services carry **TCP only** (`netstack.go:928`). That is fine for the writers, which use TCP.
- **Promote behaviour** (APIDOCS.md and Technitium's Nov 2025 clustering post):
  - The call is `POST /api/admin/cluster/secondary/promote` without `forceDeletePrimary`. It resyncs from the live primary, then removes it from the cluster.
  - The old primary is **removed, not demoted**. It keeps its zones. `initJoin` makes it a secondary again and overwrites its Allowed, Blocked, Apps, Settings and Administration sections.
  - Users, permissions, API tokens, apps and `tsigKeys` are synced across the cluster.
  - **Undocumented:** whether per-zone options survive (the hand-set *override catalog zone transfer* flag on the `<root domain>` zone), what happens to the TLSA records, and whether leftover zones block a re-join.

## What changes for the writers

| Writer | Today | After PR A |
| --- | --- | --- |
| Pulumi `technitiumProvider` (`components/globals.ts:138`) | `https://dns-celestia.<tailnet>:53443` | `https://dns-primary.<tailnet>:53443` |
| TLS name + query-logs-sync `TECHNITIUM_HOST` (OpenBao `apps/technitium/api-key` `hostname`) | `celestia.dns.<root domain>:53443` | `dns-primary.<tailnet>:53443`. A one-time edit, and moves never need another |
| Bootstrap-critical egress (`bootstrap.yaml`) | `dns-celestia` | `dns-primary`, tailnet-fqdn `dns-primary.<tailnet>`, ports 53/tcp and 53443/tcp |
| external-dns `--rfc2136-host` | `dns-celestia.tailscale-system.svc.cluster.local` | `dns-primary.tailscale-system.svc.cluster.local` |

The cluster's own traffic (config sync, NOTIFY, the secondaries' primary URL) keeps using each
node's own name. Technitium manages that, not the VIP.

## Phases

### 0. Gate (must pass before the cutover is scheduled)

1. Get Alpha Site's exporters scraping again. Explain the full swap and fix it if needed.
   Collect about a week of load and memory history.
   - **node-exporter** (diagnosed 2026-12-25) is healthy but unreachable. It runs with
     `network_mode: host`, and Prometheus reaches it through `extra_hosts:
     node-exporter:host-gateway`. Alpha Site's Docker 29.0.2 wrote `invalid IP` for that entry
     when Prometheus was recreated on 2026-12-12, while Celestia's 29.6.1 wrote `172.17.0.1`.
     The fix PR scrapes `${ipAddress}:9100` instead, with no dependency on host-gateway.
   - **pve-exporter** has been commented out on every Dockge host since 2026-05-25, and its
     `PVE_USER` / `PVE_TOKEN_*` variables were never set anywhere. It is being re-enabled on
     Alpha Site alone as a trial (its own host-only stack, plus a hand-made PVEAuditor token in
     OpenBao). It is not needed for this gate: the LXC's limits can be read from the
     Proxmox API.
2. Sample peak RSS for `technitium`, `authentik-server` and `authentik-worker` from `/proc`
   across that week. Limits are 1.5× each peak, and technitium is fixed at `2g`.
3. **Live-test the VIP mechanics** on a scratch `tag:dns` container (tailscale v1.106.6) with a
   throwaway service, for example `svc:dns-test`, before PR A. The source answers how
   containerboot behaves; these depend on the coordination server, so only a live run shows them:
   - The service is **approved automatically** (`autoApprovers.services` with `tag:dns`), and
     the console's port definition (`tcp:53`, `tcp:53443`) accepts what the node reports.
   - A **certificate is issued for `dns-test.<tailnet>`** to the host (the service name is in its
     `CertDomains`), so HTTPS on 53443 terminates with that name.
   - TUN mode (`TS_USERSPACE=false`) serves both TCP 53 and HTTPS 53443 to a backend on
     `127.0.0.1`.
   - An **atomic rename** of the file in a **directory** bind mount is picked up live.
   - **`{}` + `tailscale serve drain`** removes the node as a host, and traffic stops reaching it.
     Writing `{}` alone, without the drain, is tested too, to see whether control keeps
     routing to a node with no handlers.
   - With two hosts advertising, traffic goes to one, and draining that one moves traffic to the other.
   - A **`docker kill`** (no graceful stop) leaves a stale advertisement, and the restart either clears it or doesn't. Record which.

   **The PR A design depends on these.** If approval, the certificate or the drain fails, stop and
   rethink the advertiser.
4. Work out how to enable the memory cgroup on the jiangcuo ARM64 Proxmox kernel
   (cmdline `cgroup_enable=memory`, or its equivalent), and how to undo it.
5. With an admin token (the MCP token is denied `cluster/state`), confirm that every node is
   Connected and on the same version.
6. Back up both nodes (Settings → Backup). Record the `<root domain>` zone's Zone Options on
   Celestia: the transfer override, the allow list, the TSIG names and the record count.

### 1. PR A: the alias, with Celestia still primary (no behaviour change)

1. `stacks/unifi-network`: a `tailscale.Service` named `svc:dns-primary`, tags `tag:dns`, ports
   `tcp:53` and `tcp:53443`, `protect` + `retainOnDelete`.
2. `docker/_common/technitium/`:
   - `serve/serve.json` holds one substitution, `${TECHNITIUM_SERVE_CONFIG}`. `stacks/home` sets it
     per host from `DNS_CLUSTER_IS_PRIMARY`: the primary gets the service config below, and every
     other host gets `{}`. **Never an empty file**, because an empty file is skipped and whatever
     was served before stays.
   - Build the JSON in TypeScript and interpolate `globals.tailscaleDomain` there. `deployStacks`
     applies `args.variables` **after** the built-in `${tailscaleDomain}` replacement
     (`components/DockgeLxc.ts:912`), so a `${tailscaleDomain}` inside the variable's value would
     reach the file unexpanded. The tailnet name never lands in git.
   - Shape for the primary (`<tailnet>` rendered):
     ```json
     {"Services": {"svc:dns-primary": {
       "TCP": {"53": {"TCPForward": "127.0.0.1:53"}, "53443": {"HTTPS": true}},
       "Web": {"dns-primary.<tailnet>:53443": {"Handlers": {"/": {"Proxy": "https+insecure://127.0.0.1:53443"}}}}
     }}}
     ```
     53443 is HTTPS **from the first deploy**. Changing a port's serve type later is fatal.
   - `technitium-ts` gets `TS_SERVE_CONFIG=/serve/serve.json` with `./serve` bind-mounted as a
     **directory** (an editor's save-by-rename would leave a single-file mount on the old inode).
     It also gets `stop_grace_period: 30s`: containerboot un-advertises on stop and then waits 20 s,
     and Docker's default is 10 s.
3. `stacks/home/index.ts`: Celestia `true` (already set), Alpha Site `false` (new). Check that
   every other host that ships `_common/technitium` sets it too.
4. `bootstrap.yaml`: a hand-maintained `dns-primary` egress Service, its probes and an alert.
   A header entry explains why it is bootstrap-critical, as `dns-celestia`'s does.
5. Repoint the writers: `globals.ts` → `dns-primary`, and the external-dns `--rfc2136-host`. Hand-edit
   the OpenBao `hostname` when the PR merges.
6. **Gate:** `pulumi preview` on `unifi-network` and one `StandardDns` stack should show a
   provider-config diff and **zero replaces**.
7. Roll out in one daytime home-stack run. **Every** Dockge host's `technitium-ts` is
   recreated, and DNS on each blips. Then check each host:
   - `technitium-ts` has `eth0`, and `:53` answers. This is the `netbird-gateway` :53 race; see project memory.
   - `tailscale serve status` on Celestia shows `svc:dns-primary`, and on the others shows nothing.
   - From the cluster, `https://dns-primary.<tailnet>:53443` answers with the `dns-primary` certificate.
   - external-dns syncs cleanly (no `bad xfr rcode`).
   - a query-logs-sync run succeeds.
8. Let it run for several days. Nothing has changed except the name.

### 2. Cutover window (daytime, after the milky-way move settles)

1. **Freeze writers:** suspend the Pulumi operator Stacks and scale `external-dns-technitium`
   to 0.
2. **Pi first:** upgrade Docker on the Alpha Site LXC to 29.6.1 (Celestia's version), enable
   the memory cgroup, and reboot the Pi once for both. Celestia is still primary and
   still advertising the VIP. Afterwards, check that Prometheus's `extra_hosts` entries resolve
   (no `invalid IP` in its `/etc/hosts`). **If authentik, bao-transit or technitium don't come back
   clean, call off the cutover**, unfreeze, and stop here.
3. Add the `mem_limit`s: technitium `2g`, authentik server and worker at 1.5× their phase-0 peaks.
   They go in Alpha Site's host-override compose or `_common` with variables; choose in PR A's review.
   Apply them on the host by hand, because the home stack is frozen. Git follows in step 9.
4. On Alpha Site: `POST https://alpha-site.dns.<root domain>:53443/api/admin/cluster/secondary/promote`
   (admin token, `forceDeletePrimary` unset).
5. Verify on Alpha Site:
   - `cluster/state` lists Luna, Skystar and equestria as Connected, and Celestia is gone.
   - The `<root domain>` zone is a local Forwarder zone with the same record count.
   - Its Zone Options match the phase 0 snapshot. **Re-set the transfer override by hand if it was lost.** Without it, external-dns AXFR is REFUSED.
6. Move the VIP **by hand**, in `/opt/stacks/technitium/serve/` on each host. Write every file
   **atomically**: a temp file in the same directory, then `mv`. A half-written JSON crashes containerboot.
   1. Alpha Site: write the primary's service config. Wait until `tailscale serve status` in
      `technitium-ts` shows `svc:dns-primary`. If it hasn't appeared after ~30 s, run
      `tailscale serve advertise svc:dns-primary`.
   2. Celestia: write `{}`, **then** run `tailscale serve drain svc:dns-primary` in its
      `technitium-ts`. A drain on its own is undone while the file still lists the service.
   3. Confirm from the cluster that `dns-primary` reaches Alpha Site:
      `cluster/state` through the VIP names Alpha Site as primary.
7. Point any secondary that still names Celestia at the new primary with `secondary/updatePrimary`. **Re-join
   Celestia** with `initJoin` against Alpha Site. If leftover local catalog zones block the join,
   delete them (they are in the backup) and join again.
8. Unfreeze: scale external-dns back up and resume the Stacks. Confirm a clean external-dns
   sync and a clean `pulumi preview`.
9. Land the git change: `DNS_CLUSTER_IS_PRIMARY` Alpha Site `true` and Celestia `false`, plus the
   limits. Only the serve file's contents change, and they already match what was written by
   hand, so the next home-stack run recreates no sidecar.

### 3. Afterwards

- After a week: a cleanup PR returns `dns-celestia` to the generated egress set (the reverse
  ownership move, with Flux and Pulumi state handled in order). Only `dns-primary` stays carved out.
- Add a **Celestia-off check to Battery Stage 4** in `docs/cluster-consolidation/20-low-power-tier.md`:
  with Celestia's technitium stopped, external-dns still writes through `svc:dns-primary`, and the
  secondaries keep syncing.
- Write the follow-up plan for moving the Pulumi state endpoint off Celestia's Garage.
- Update `docs/codebase/DOCKER.md`, `bootstrap/RUNBOOK.md` (how to move the primary: promote,
  then hand-move the VIP, then flip the variable) and the comments that name `dns-celestia` as primary.

## Rollback

- **Before step 2.4:** nothing has moved. Unfreeze.
- **After the promote:** freeze, `secondary/promote` on Celestia, hand-move the VIP back (add on
  Celestia, then `{}` + drain on Alpha Site), re-join Alpha Site, flip the variable back. The writers never change, because they point at the alias.

## Risks

- **Single PoE switch.** The Pi's uptime depends on the switch that powers it. A primary
  outage still fails every Pulumi stack (the fail-hard ping is kept) and stalls external-dns.
- **Load concentration.** The Pi already runs authentik, bao-transit, the authentik PG
  standby and the VIP. Phase 0 and the new memory limits cover this.
- **The Docker upgrade and the cgroup reboot** take authentik and bao-transit down along with DNS. Stopping the cutover if the Pi doesn't come back clean
  limits the damage to one reboot.
- **No rehearsal.** The undocumented promote behaviour is checked live in steps 2.5 and 2.7.
- **A crash leaves the VIP advertised.** If the primary's `technitium-ts` dies without a graceful
  stop (OOM, `docker kill`, a containerboot `log.Fatalf`), its advertisement can outlive it. A
  later move then needs a drain on that node once it is back. Phase 0.3 records what actually
  happens.

## As run (2026-12-25)

What the rollout did differently from the phases above, and why.

- **PR A became three PRs.** #3717 created `svc:dns-primary` and its auto-approval (unifi-network).
  #3718 made the sidecar advertise it. a third PR repointed the writers. The selector is a
  `servesDnsPrimary` argument on `DockgeLxc` (default `false`; since replaced by `TECHNITIUM_PRIMARY_CLUSTER`), not `DNS_CLUSTER_IS_PRIMARY`.
  That variable is still unread and is left alone, because changing `.env` recreates the sidecar.
- **The VIP was proven on Alpha Site, a secondary, and stayed there.** A containerboot crash
  there takes down one host's DNS, not the primary that every stack pings. The VIP was
  already on the node being promoted, so step 2.6 (move the VIP by hand) went away. The writers
  were repointed inside the freeze, together with the promote.
- **Phase 0.3 (the live test on a scratch container) was skipped.** Approval, the certificate and
  TUN serving were proven in production on Alpha Site instead: `approved:auto`, a Let's Encrypt
  certificate for `dns-primary.<tailnet>`, and both probes green.
- **The week of history and the post-milky-way soak were waived.**
- **Limits.** technitium gets `mem_limit: 2g` in `_common` (every host). The authentik
  limits already in `docker/alpha-site/authentik` (server 1500m, worker 1g) are well above
  1.5× the 6-day `VmHWM` peaks (545 MiB and 295 MiB), so they stay as they are.
- **The TLS name moved into code.** `technitiumTlsServerName` is now `dns-primary.<tailnet>`,
  tailscale serve's own certificate, rather than the OpenBao item's `hostname`. That field is
  still edited by hand, for query-logs-sync.
- **Alerts.** Blackbox results carry `job="probe/tailscale-system/<name>"` and no `probe` label,
  so every alert in `bootstrap.yaml` had matched nothing. All four now match on `job`, and
  `TechnitiumPrimaryVipDown` is critical.
- **Pi window.** Docker went to 29.6.1, with containerd 2.2.5 and compose 5.3.0 pinned to Celestia's versions.
  The memory cgroup was enabled by adding `cgroup_enable=memory` to `/boot/firmware/cmdline.txt`; the
  Raspberry Pi firmware puts `cgroup_disable=memory` ahead of it, and the later flag wins. Docker had
  **dropped** every `mem_limit` when these containers were created on the old kernel, so the stacks
  that carry one were force-recreated: authentik, authentik-pg-standby, postgres, backrest and
  garage-backup. authentik-vip was left alone, so its 64m limit waits for the next recreate. PatchMon's
  boot-time CIS scan (`oscap`) held the Pi's load near 24 for 20+ minutes, and authentik took ~6 min
  to come up until the scan was reniced.
- **The promote dropped the `<root domain>` zone's options.** The records (447) and both TSIG keys
  survived, but the transfer override, transfer ACL, TSIG names, `update: Allow` with its two
  external-dns security policies, and `queryAccess` reset to the defaults. They were restored from
  the phase-0 snapshot with `zones/options/set`. Pulumi re-applies only the ACL and TSIG names.
- **Re-joining Celestia** needed three fixes:
  1. delete its leftover `dns.<root domain>` zone, which blocks `initJoin`;
  2. pass `ignoreCertificateErrors=true`: DANE validation of the primary fails, because the node's
     resolver is MagicDNS, which strips RRSIGs ("missing RRSIG for . DNSKEY"); the join runs over
     the tailnet;
  3. delete its old local `<root domain>` Forwarder zone, which the join kept outside the catalog,
     then run `admin/cluster/secondary/resync`. Celestia served no internal overrides for those
     ~2 minutes.
