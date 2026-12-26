# Bootstrap and break-glass runbook

> **Moved here from `david-driscoll/vault` on 2026-08-22.** That repo is retired and
> archived; its `bootstrap/`, `docs/openbao-migration/` and `stacks/vault` now live in
> home-operations, unchanged except for path references. Where the text below says
> "this repo" it now means home-operations. The archived copy is frozen — every
> rotation or re-mint from now on updates the files HERE and nowhere else.

> **Status: partially built.** Steps are marked ⏳ where the infrastructure they describe
> does not exist yet. Phases refer to the migration plan; see `INVENTORY.md` for what is
> already in place. Do not assume a ⏳ step works — verify before you need it.

Read `INVENTORY.md` first. It tells you which secrets exist and where. This file tells you
what to do with them.

---

## Prerequisites for everything below

- One of the two post-quantum age keys (1Password items `age.pq.key`, `age.estate.pq.key`;
  `bootstrap/INVENTORY.md` §1) reachable by `sops`: `SOPS_AGE_KEY_CMD`, `SOPS_AGE_KEY`, or
  `SOPS_AGE_KEY_FILE` pointing at a file holding it. "`age.key`" below means that key.
- `mise install` complete in this repo (`sops`, `age`, `kubectl`, `topf`, `talosctl`, `flux`); `bao` is not pinned here, install it separately
- Tailscale connectivity to alpha-site

If you have neither key, stop. Nothing below is possible without it, and there is no
way to derive it. Recovery in that case means re-keying from whatever plaintext survives.

---

## Scenario 0 — first-time setup of bao-transit

`bootstrap/openbao/bao-transit.sh` does this. It is idempotent: each step checks first
and skips what is already done, so a re-run after a partial failure resumes.

```sh
export BAO_ADDR=http://<ALPHA_SITE_TAILSCALE_IP>:8200
export SOPS_AGE_KEY_FILE=/path/to/age.key

./bootstrap/openbao/bao-transit.sh status   # changes nothing — safe any time
./bootstrap/openbao/bao-transit.sh init
```

`init` initialises, enables transit, creates the `openbao-equestria-unseal` key, writes
the `equestria-unseal` policy, issues an orphan periodic token, then **revokes the root
token it minted**. It writes `recovery-keys.sops.yaml` and `transit-token.sops.yaml`
encrypted — no secret is printed or written in plaintext at any point.

Root is deliberately not retained. Regenerate one from the recovery shares if you ever
need it.

`status` is also the monitoring command: run it while waiting for the stack to come up.
It distinguishes *unreachable* (not deployed yet) from *sealed* (deployed, but the static
seal did not take), which are different problems.

---

## Scenario A — OpenBao is sealed after a restart

Expected symptom: pods running, `bao status` reports `Sealed: true`, ExternalSecrets stop
refreshing (existing Secrets keep their last-synced values).

Normally this resolves itself: the equestria cluster auto-unseals via `seal "transit"`
against `bao-transit` on alpha-site. If it has not:

1. Check alpha-site reachability first — this is the usual cause.
   ```sh
   tailscale ping alpha-site
   curl -s http://<ALPHA_SITE_TAILSCALE_IP>:8200/v1/sys/health | jq
   ```
2. If `bao-transit` is itself sealed, unseal it. It uses `seal "static"`, so it should
   self-unseal on boot; if the key file did not mount, re-apply it:
   ```sh
   sops --decrypt bootstrap/openbao/alpha-site-static-unseal.sops.yaml
   # place at the path the bao-transit container expects, then restart it
   ```
3. Once `bao-transit` is healthy, restart the equestria OpenBao pods. They will unseal
   on their own.

**Known trade-off:** transit unseal means equestria's OpenBao cannot start while
alpha-site is down. Already-unsealed pods keep serving, so a brief alpha-site outage is
survivable — but do not roll the StatefulSet during one.

---

## Scenario B — break-glass: the equestria cluster is gone

Goal: get secret reads working again without rebuilding Kubernetes first.

The pieces: the `openbao-replica` CronJob in equestria ships an age-encrypted `pg_dump`
of the `openbao` database nightly (03:00) to the `bao-standby` stack on the dockge-as
LXC, 30-day retention. The stack's `standby-postgres` and `bao-standby` containers are
stopped by default behind a compose profile (`break-glass`) — only its dump receiver
runs.

1. **Confirm you have a dump.** They land in `/opt/stacks-data/bao-standby/dumps` on
   dockge-as, named `openbao-YYYYMMDD-HHMMSS.sql.age`.
   ```sh
   ssh root@dockge-as.<tailscale-domain> 'ls -lt /opt/stacks-data/bao-standby/dumps | head'
   ```
   If Scenario D has reported green within the last month, the newest dump is known
   restorable. If it has not, keep going — but expect surprises.
2. **Decrypt it — NOT on alpha-site.** The dump carries an age layer *on top of*
   OpenBao's own encryption, deliberately: that host also holds the transit key, so
   possession of it alone must not be sufficient. Copy the dump to a machine holding
   `age.key`, decrypt there, copy the plaintext `.sql` back:
   ```sh
   age --decrypt -i "$SOPS_AGE_KEY_FILE" openbao-<stamp>.sql.age > openbao.sql
   ```
   Dumps from 2026-12-19 on are encrypted to the post-quantum keys (`age1pq1…`), so this
   needs **age 1.3 or newer** and a post-quantum identity (1Password items `age.pq.key`
   or `age.estate.pq.key`). An older dump needs one of the two retired classic keys.
   The in-cluster `sops-age` Secret lost the classic key at `finalize`, so the restore-test
   (Scenario D) cannot open those dumps; only a human holding a classic key can. The last
   one is `openbao-20261218-080004.sql.age`, and the 30-day prune removes it with the
   2027-01-17 nightly run (2027-01-18 at the latest, and later only if dumps stop
   succeeding, because pruning runs after a successful upload). The classic key is in the
   1Password item `age.key` (vault `Development`), where `scripts/age-pq-rekey.sh` read it
   from. Keep it at least until then.
3. **Restore and start the standby.** `restore.sh` in the stack directory drives the
   whole sequence: starts `standby-postgres`, restores (refusing a non-empty database
   or a still-encrypted file), then starts `bao-standby` with the transit token you
   supply from `bootstrap/openbao/transit-token.sops.yaml`
   (`sops -d --extract '["token"]'` it on the machine with `age.key`):
   ```sh
   # on dockge-as
   cd /opt/stacks/bao-standby
   BAO_STANDBY_TRANSIT_TOKEN=<token> bash restore.sh /path/to/openbao.sql
   ```
4. **It unseals via the same transit key**, so `bao-transit` must be healthy — see
   Scenario A step 2. `restore.sh` waits for `"sealed":false` and fails loudly if it
   never comes.
5. **Verify before trusting it:**
   ```sh
   export BAO_ADDR=https://bao-standby.<tailscale-domain>   # or http://<dockge-as tailnet IP>:8201
   bao status                                          # unsealed, active
   bao kv get secrets/third-party-tokens/cloudflare/dns-zone  # canary read
   ```
   The canary read needs a token. **Reach for an AppRole first — they ride inside the
   dump**, so they exist the moment the restore finishes: the pulumi AppRole
   (`bootstrap/openbao/pulumi-approle.sops.yaml`) or the restore-test AppRole
   (`bootstrap/openbao/restore-test-approle.sops.yaml`, canary-read only):
   ```sh
   bao write auth/approle/login role_id=<role_id> secret_id=<secret_id>
   ```

   **If you genuinely need root**, use `root-ceremony.sh` — not
   `bao operator generate-root`, which speaks only the authenticated
   `sys/generate-root-token/*` path and 403s without a policy that grants it (that is
   the whole reason the break-glass AppRole exists). Two things about the standby
   differ from equestria and both matter:

   - `BAO_ADDR` must point at the **single** standby container. That is already true
     here — the standby is one node, so the pod fan-out hazard that applies inside the
     equestria cluster (see "Things that will bite you") does not arise. Still point it
     at the container directly, never at a Service or ingress that could fan out.
   - The script's own preflight (`probe`) proves reachability and share decryption
     **without consuming anything**. Always run it first.

   ```sh
   export BAO_ADDR=http://<dockge-as tailnet IP>:8201
   export SOPS_AGE_KEY_FILE=<path to age.key>
   ./bootstrap/openbao/root-ceremony.sh probe    # consumes nothing
   ./bootstrap/openbao/root-ceremony.sh run
   ```

   The old instruction here — set `disable_unauthed_generate_root_endpoints = false`
   and restart the container — is **wrong and unnecessary**. That flag is not set in
   the estate's config at all; the unauthenticated endpoints are already reachable. The
   belief that they 403 came from measuring with the CLI, which contacts the *other*
   endpoint. See STATUS.md, "facts established the hard way".
6. **Re-point consumers.** ESO in any surviving cluster needs its `ClusterSecretStore`
   server address changed to the standby. Pulumi and laptops need `BAO_ADDR` changed.
   From a tagged tailnet host both the Traefik route and the direct `:8201` port work;
   from a cluster's pods, the port must first be declared on that cluster's dockge-as
   egress Service — `kubernetes/apps/tailscale-system/services/bootstrap.yaml`, which is
   plain checked-in YAML precisely so this step needs nothing but SOPS and an age key.
   Add a matching grant in `stacks/unifi-network/acl-manager.ts` in the same change, or
   the port is forwarded and the connection then dies in the ACL, which reads from the
   pod as the far end being down.

   > Every **other** egress Service (`proxmox-*`, `pbs-*`, `dns-*`, `dockge-luna`,
   > `dockge-skystar`, …) is generated by `stacks/unifi-network/tailnet-egress.ts` and is
   > NOT editable in git. Only `bootstrap.yaml` (dockge-as, dockge-celestia) and
   > `equestria-kubeproxy.yaml` are hand-maintained — they are the ones the Pulumi
   > operator itself needs in order to run, so they must never depend on Pulumi.
7. **Afterwards**, stand the standby back down — it must not keep running on the host
   that also holds the transit key:
   ```sh
   cd /opt/stacks/bao-standby && docker compose --profile break-glass down
   # wipe /opt/stacks-data/bao-standby/postgres if the restored state should not linger
   ```

**What this does not give you:** anything written to OpenBao since the last nightly dump.
RPO is up to 24 hours.

---

## Scenario C — total rebuild from nothing

Order matters. Each step depends on the one before it.

1. **Recover `age.key`.** Everything else is gated on this.
2. **Talos + Kubernetes** — in this repo (`talos/`, rendered and applied by TOPF through the
   `mise run talos:*` tasks: `talos:add-node <ip>` per node while it sits in maintenance mode,
   then bootstrap etcd once on the first control plane (`talosctl bootstrap`); needs `age.key` +
   `talos/talsecret.sops.yaml`). See `talos/README.md`.
   45+ min. Do not cancel. Read `docs/cluster-consolidation/` first — it records the
   traps the consolidation hit.
3. **Cluster bootstrap secrets and CRDs:** `bootstrap/helmfile.yaml` plus the sops files
   under `kubernetes/components/common/` (sops-age, cluster-secrets, shared-secrets).
4. **Flux syncs**, which brings up CNPG, then the `openbao` database.
5. **OpenBao** — restore the database from the alpha-site dump (Scenario B steps 1–2,
   restored into the CNPG `openbao` database instead of the standby), or re-initialise
   from scratch if you accept losing everything.
6. **Unseal** via `bao-transit` (Scenario A).
7. **Verify** with the canary read, then let ESO reconcile.

If step 5 finds no usable dump, the estate's secrets are gone. That is what the nightly
replication and the monthly restore test exist to prevent — see Scenario D.

---

## Scenario E — the Pulumi state backend

Every stack's state is in bucket **`pulumi-state`** on the dockge Garage cluster
(celestia/luna/skystar), one prefix per Stack, reached at
`http://dockge-celestia.<tailnet>:3900` with region `garage`. The bucket and its keys are
bootstrap-tier: made by hand (the ceremony in `docs/garage-offsite-s3.md`, "Pulumi state"),
never by a stack, because `stacks/system` keeps its own state there.

**Reaching it with OpenBao down.** The two values a local run needs both have SOPS copies:

```bash
# the key reaches the state; the passphrase decrypts it
eval "$(sops -d --output-type dotenv bootstrap/openbao/pulumi-state-s3.sops.yaml \
  | sed -e 's/^username=/export AWS_ACCESS_KEY_ID=/' -e 's/^password=/export AWS_SECRET_ACCESS_KEY=/')"
export AWS_REGION=garage
export PULUMI_CONFIG_PASSPHRASE="$(sops -d --extract '["passphrase"]' bootstrap/openbao/pulumi-passphrase.sops.yaml)"
cd stacks/<stack> && pulumi stack ls   # PULUMI_BACKEND_URL comes from its .mise.toml
```

**celestia is down.** The backend URL is pinned to celestia's egress. The data is still on
luna (replication factor 3), so point `PULUMI_BACKEND_URL`'s `endpoint=` at
`dockge-luna.<tailnet>:3900` from a tailnet machine. The in-cluster egress Service only
exists for celestia.

**The bucket is lost or a checkpoint is corrupted.** Two independent copies:

1. **alpha-site** — the standalone Garage in `docker/alpha-site/garage-backup`, bucket
   `pulumi-state-backup`: `mirror/` (hourly, the current checkpoints) and
   `snapshots/<YYYY-MM-DD>/` (daily, 30 days). Copy the prefix you need back with
   `rclone copy`, or point a read-only `pulumi stack export` at it directly.
2. **backrest** — plan `pulumi-state` on celestia (restic, copied to luna and skystar).
   Restore the snapshot into a directory, then `rclone copy` it into the bucket.

Neither holds `.pulumi/history/`. `.pulumi/meta.yaml` plus `.pulumi/stacks/**` is
everything `pulumi` needs to operate.

---

## Scenario D — verifying the backup

An unverified backup is not a backup. The `openbao-replica` restore-test CronJob
(equestria, kube-system, monthly on the 1st at 05:00) runs Scenario B as a drill with
nothing mocked:

1. Pulls the NEWEST dump back from alpha-site over the same SFTP path the nightly job
   ships through — and fails if it is older than 3 days, because a clean restore of a
   stale dump is still a dead replication pipeline
2. Decrypts it with the estate age identity (the in-cluster `sops-age` Secret — the
   same key a human would use in Scenario B step 2)
3. Restores into a scratch Postgres sidecar, then starts a throwaway `bao` against it
   and lets it unseal via the real transit key on alpha-site
4. Logs in with the restore-test AppRole and reads the canary key
   (`secrets/third-party-tokens/cloudflare/dns-zone`)
5. Reports to the `OpenBao Break Glass` Gatus group on uptime — which pages on an
   explicit failure AND on silence: the nightly-dump heartbeat lapses after 26h, the
   restore-test heartbeat after 33 days, and both re-page daily until fixed

**If the restore-test endpoint is red or has not reported green in over a month, treat
the backup as untrusted** and run Scenario B manually as a drill. To re-run the check
without waiting for the 1st:

```sh
kubectl -n kube-system create job --from=cronjob/openbao-replica-restore-test restore-test-drill
```

One-time provisioning: the AppRole the test logs in with is minted by
`bootstrap/openbao/restore-test.sh init` (needs an admin token — see the script header),
which also prints the commands that place the credentials into the
`openbao-replica` secret. Until that has run, the test fails at approle login — loudly,
by design.

**If the canary path ever moves, the policy does not follow it.** The policy grants
exactly one path, and four places name it: this file, `restore-test.sh` (which WRITES
the policy), the `openbao-replica` HelmRelease `CANARY_PATH`, and
`docker/alpha-site/bao-standby/restore.sh`. Editing the first, third and fourth changes
what is *read*; only re-running `restore-test.sh init` under a root ceremony changes
what is *permitted*. Miss that step and the role keeps a grant on a path that no longer
exists — which is exactly what the `shared/` → `third-party-tokens/` reorganisation did
in August 2026.

`./restore-test.sh status` is the check for it: it now compares the live policy's grant
against `CANARY_PATH` and exits non-zero on drift, instead of reporting that the policy
"exists".

---

## Scenario F — moving the Technitium primary

Every writer names the primary through the tailnet VIP **`svc:dns-primary`**, never a node:
the Pulumi `technitiumProvider` and TLS name (`components/globals.ts`), external-dns
`--rfc2136-host`, and query-logs-sync (the OpenBao `apps/technitium/api-key` `hostname`). A
move therefore touches no writer. It changes only which Technitium node is primary and which
host's `technitium-ts` advertises the VIP. That is the `servesDnsPrimary` flag on one
`DockgeLxc` in `stacks/home/index.ts`, rendered by `components/technitiumServe.ts`.

The first move was Celestia to Alpha Site on 2026-12-25. What it ran into is in
`docs/plans/technitium-primary-alpha-site.md`, "As run". Below, OLD is the current primary and
NEW is the secondary taking over, each a Dockge host name (`alpha-site`, `celestia`, `luna`,
`skystar`).

**What you need:**

- The admin API token, OpenBao `secrets/apps/technitium/api-key` field `credential`. The
  Technitium MCP's token is denied `admin/cluster/*`.
- For the re-join, the admin login, `secrets/apps/technitium/admin` fields `username` and `password`.
- A shell in the cluster, or anywhere that resolves the `dns-<node>` egress Services.

Keep each credential in a 600 file, and don't put it on a command line:

```bash
R=$(scripts/private-name ROOT_DOMAIN); T=$(scripts/private-name TAILSCALE_DOMAIN)
# tapi <node|primary> <api path> [curl args]: through the node's egress, with the
# node's own certificate name; "primary" goes through the VIP.
tapi() {
  local node=$1 path=$2 name svc; shift 2
  if [ "$node" = primary ]; then name=dns-primary.$T svc=dns-primary; else name=$node.dns.$R svc=dns-$node; fi
  curl -sS --connect-to "$name:53443:$svc.tailscale-system.svc.cluster.local:53443" \
    "https://$name:53443/api/$path" --data-urlencode token@technitium.key "$@"
}
```

### Before the window

1. `tapi NEW admin/cluster/state`. Every node should be `Connected` and on the same Technitium version.
2. Back up OLD and NEW (Settings → Backup). The zip holds secrets, so keep it off shared disks.
3. Snapshot the `<root domain>` zone's options on OLD:
   `tapi OLD zones/options/get --data-urlencode "zone=$R" > zone-options.json`.
   **The promote resets them** (2026-12-25), and Pulumi re-applies only the transfer ACL and TSIG names.

### The window (daytime)

1. **Freeze the writers.** Check that no Stack is mid-update (`kubectl -n pulumi get stacks`
   all Ready). Then:

   ```bash
   flux suspend helmrelease -n pulumi pulumi-operator
   flux suspend helmrelease -n network technitium-dns
   kubectl -n pulumi scale deploy pulumi-operator-controller-manager --replicas 0
   kubectl -n network scale deploy external-dns-technitium --replicas 0
   ```

2. **Promote NEW:** `tapi NEW admin/cluster/secondary/promote`. Leave `forceDeletePrimary`
   unset. NEW resyncs from OLD, then removes OLD from the cluster. OLD is removed, not demoted,
   and keeps its zones.
3. **Check NEW.**
   - `tapi NEW admin/cluster/state` shows the other secondaries `Connected` (no
     `updatePrimary` was needed in 2026-12) and no OLD.
   - Compare `zones/options/get` for `<root domain>` against the snapshot. Restore anything
     that was reset with `zones/options/set`: the transfer override, transfer ACL, TSIG key
     names, `update: Allow` and its security policies (a pipe-separated table), and
     `queryAccess`. **Without the transfer override, external-dns AXFR is REFUSED.**
4. **Move the VIP by hand.** The home Stack is frozen. Write each file atomically, as a temp
   file in the same directory followed by `mv`: containerboot exits on half-written JSON, and
   technitium goes down with it. On NEW's Dockge LXC:

   ```bash
   # render on a repo checkout; byte-identical to what Pulumi will write later
   node --input-type=module -e 'import {technitiumServeConfig} from "components/technitiumServe.ts";
     process.stdout.write(technitiumServeConfig(true, process.argv[1]))' "$T" > serve.json
   # copy it to NEW, then there:
   cd /opt/stacks/technitium && cp serve.json serve/.new && mv -f serve/.new serve/serve.json
   docker exec technitium-ts tailscale serve status   # svc:dns-primary within ~30 s
   ```

   Then on OLD:
   `printf '{}\n' > serve/.new && mv -f serve/.new serve/serve.json && docker exec technitium-ts tailscale serve drain svc:dns-primary`.
   Write `{}` before draining. A drain is undone while the file still lists the service, and
   `{}` alone leaves the advertisement in place.
5. **Check the VIP.** `tapi primary admin/cluster/state` should report NEW as `dnsServerDomain`.
   `TechnitiumPrimaryVipDown` (critical) and the `dns-primary` probes in
   `kubernetes/apps/tailscale-system/services/bootstrap.yaml` watch the same path.
6. **Re-join OLD as a secondary.** This is also what you'd roll back to. Clear the known blockers first:
   - Delete OLD's leftover `dns.<root domain>` zone. It blocks `initJoin` with "zone already exists".
   - Call `initJoin` on OLD as a POST:
     - `primaryNodeUrl=https://NEW.dns.<root domain>:53443/`;
     - `primaryNodeIpAddress` = NEW's technitium-ts tailnet IP, and `secondaryNodeIpAddresses`
       = OLD's (both are in `cluster/state`);
     - the admin `primaryNodeUsername` and `primaryNodePassword`, as `--data-urlencode
       primaryNodePassword@admin.pw`;
     - **`ignoreCertificateErrors=true`**. DANE validation of NEW fails because the node's
       resolver is MagicDNS, which strips RRSIGs ("missing RRSIG for . DNSKEY"). The flag
       covers only the one-off join client (`ClusterManager.cs`). The ongoing cluster link
       always validates (`ClusterNode.cs`).
   - After the join, delete OLD's old local `<root domain>` Forwarder zone, which the join kept
     outside the catalog, then `tapi OLD admin/cluster/secondary/resync`. OLD serves no
     internal overrides for the ~2 minutes this takes.
   - The node keeps using the cluster's SSO settings, not its own `DNS_SERVER_SSO_*` values,
     which only apply on a first start. So after a move every node still presents the authentik
     client the old primary was set up with. That is fine: each Dockge host's Technitium app
     allows every node's login address (`docker/_common/technitium/definition.yaml`). **Don't
     delete the old primary's app**, and check that a login starts without "Redirect URI Error"
     on NEW and at `dns-primary`.
7. **Unfreeze.** Scale both Deployments back to 1, then `flux resume` both HelmReleases.
   Check three things: external-dns logs `All records are already up to date`, every Stack
   in `kubectl -n pulumi get stacks` succeeds on its next run, and the next query-logs-sync run passes.
8. **Git follows.** A PR moves `servesDnsPrimary: true` from OLD's `DockgeLxc` to NEW's in
   `stacks/home/index.ts`, and updates the comment there. On the
   next home-stack run, `docker/_common/technitium/init.sh` finds both files already
   correct, and the drain is a no-op. Nothing is recreated.

The git flip on its own also moves the VIP: `init.sh` renames the new file into place and drains
the old host. But that needs a home-stack run, which step 1 blocks. Each host's run is a
separate command, so for a moment the VIP can be on both hosts or on neither.

**Rollback** is the same procedure with OLD and NEW swapped.

### The primary is dead ⏳ untested

Promote a live secondary with `forceDeletePrimary=true`, then do steps 3–5 on NEW only.
Writing `{}` and draining waits until the dead host is back. Until then its stale
advertisement can still draw VIP traffic: containerboot skips the graceful un-advertise on an
OOM, a `docker kill` or a bad-JSON exit. When it returns, drain it, then re-join it (step 6).

---

## Rotating the static unseal key ⏳

`seal "static"` supports rotation via `current_key_id` / `previous_key_id`. Add the new
key as `current_*`, demote the old to `previous_*`, restart, confirm unseal, then drop the
previous key on the next pass. Update
`bootstrap/openbao/alpha-site-static-unseal.sops.yaml` in the same commit.

---

## Things that will bite you

- **Never run a formatter over a `*.sops.yaml`.** A trailing-whitespace or final-newline
  rewrite invalidates the MAC and the file is permanently undecryptable. `.config/hk.pkl`
  excludes them at the top level; keep it that way.
- **The age recipient list must stay identical** across every `.sops.yaml` creation rule
  in this repo. A divergent set is how a secret becomes undecryptable on the one machine
  that needs it.
- **`bao-transit` and `bao-standby` are deliberately separate.** Co-locating them would
  put the ciphertext and the key that decrypts it in one container. They share a host,
  which already weakens this — the age layer on the dump and keeping `bao-standby` stopped
  are what compensate.
- **`bao operator generate-root` cannot mint a root token here, and never could.** It
  speaks only the authenticated `sys/generate-root-token/*` path, which 403s without a
  policy granting it — including `-status` and `-decode`, which also contact the server.
  Use `bootstrap/openbao/root-ceremony.sh`, or hold the break-glass AppRole
  (`bootstrap/openbao/break-glass-approle.sops.yaml`), whose only capability is opening
  an attempt on that path. Completing one still needs 3 of the 5 recovery shares.
- **In the cluster, point the ceremony at ONE STANDBY pod, never the ingress.**
  `sys/generate-root/*` is served by standby nodes; the active node answers
  `unsupported operation`. `bao.equestria.<root domain>` fans out across all three, so
  the attempt and the share submissions can land on different nodes — spending recovery
  shares for nothing. `root-ceremony.sh` now refuses to start in that case, but the
  remedy is yours: `kubectl -n kube-system port-forward pod/<a-standby> 18200:8200`.
- **Use `root-ceremony.sh resume`, not `run`, for a policy or auth-role edit.** `run`
  also calls `restore-test.sh init`, which refuses to overwrite an existing approle file
  and fails the whole ceremony *after* minting a root token.
- **Long-running bootstrap commands take 45+ minutes.** Cancelling one mid-flight leaves
  the cluster in a state that is harder to recover than starting over.
