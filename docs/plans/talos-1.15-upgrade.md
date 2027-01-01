# Talos 1.15.0 upgrade, then the PKI key types

> **On hold since 2027-01-01, by David's decision. Do not merge PR 3667, and do not annotate nodes.**
> The reason is [talos 15431](https://github.com/siderolabs/talos/issues/15431), open on 2027-01-01
> with no reply: "ext-iscsid becomes unresponsive and unkillable under iSCSI load". One reporter saw
> it on Talos 1.15.0 with `iscsi-tools` v0.2.0 and Longhorn 1.13.1, on 3 of 4 workers, while volumes
> reattached after all workers were rebooted. We have not reproduced it, and do not know whether
> 1.14 does the same. Review this when the next Talos version releases.

Written 2026-12-31. Cluster: equestria, seven nodes, Talos v1.14.8, Kubernetes v1.37.4.
This is a plan. Nothing in it has been applied, upgraded or rotated.

Release notes: <https://github.com/siderolabs/talos/releases/tag/v1.15.0>.

## Summary

- **Do not merge [PR 3667](https://github.com/david-driscoll/home-operations/pull/3667) yet.**
  Merging it starts the rollout, and with it our three control-plane configs stop validating.
- One config change lands first. It was tested: no change on the nodes today, and all seven
  configs validate on 1.15.0.
- The upgrade changes no key. Of our CAs, only the Talos API CA has a post-quantum option
  (ML-DSA-65). Rotate that one after the upgrade has soaked, and leave the rest.

Order:

1. Config PR ([below](#the-config-change)).
2. PR 3667, rebased on it. tuppr rolls the nodes ([rollout](#rollout)).
3. Soak, then apply the 1.15 machine config node by node ([first apply](#the-first-apply-after-the-upgrade)).
4. Fix the rotation task and runbook ([gaps](#rotation-task-and-runbook-gaps)).
5. Rotate the Talos API CA ([steps](#talos-api-ca-rotation)).

## Offline render and validation

TOPF 0.7.0 (vendors Talos 1.15.0), `topf render`, then `talosctl validate --mode metal --strict`
with a `talosctl` of the same version as the render. The 1.15.0 binary's checksum was verified
against the release. Renders were made in a private directory outside the repo and deleted.

| Node | Role | 1.14.8, repo today | 1.15.0, repo today | 1.15.0, with the config change |
|---|---|---|---|---|
| milky-way | control plane | valid | **invalid** | valid |
| othalla | control plane | valid | **invalid** | valid |
| pegasus | control plane | valid | **invalid** | valid |
| fluttershy | worker | valid | valid | valid |
| hard-hat | worker | valid | valid | valid |
| kerfuffle | worker | valid | valid | valid |
| shining-armor | worker | valid | valid | valid |

The error on each control plane:

```text
* v1alpha1.Config: key/cert combination should not be empty
* etcd config is already set in v1alpha1 config (.cluster.etcd)
* etcd config is already set in v1alpha1 config (.cluster.etcd)
```

A 1.15 render generates `EtcdCAConfig` and `EtcdMemberConfig`. Neither can be combined with the
`.cluster.etcd` section that `talos/control-plane/10-cluster.yaml` patches.

While it is broken, `talos:validate-config` fails. Every task that depends on it is blocked:
`talos:apply*`, `talos:diff`, the break-glass `talos:upgrade-node`, and `talos:rotate-ca`.
tuppr does not use our render, so it would carry on upgrading regardless.

## The config change

Move the etcd settings out of `talos/control-plane/10-cluster.yaml` into a new
`talos/control-plane/14-etcd.yaml.tpl` that follows the Talos version of the node:

```yaml
{{- $v := .Node.RuntimeData.TalosVersion | default .TalosVersion | trimPrefix "v" }}
{{- if hasPrefix "1.14." $v }}
cluster:
  etcd:
    extraArgs:
      listen-metrics-urls: http://0.0.0.0:2381
      quota-backend-bytes: 4294967296
      election-timeout: 5000
    advertisedSubnets:
      - 10.10.0.0/16
      - "!10.10.255.10/32"
{{- else }}
apiVersion: v1alpha1
kind: EtcdMemberConfig
extraArgs:
  listen-metrics-urls: http://0.0.0.0:2381
  quota-backend-bytes: "4294967296"
  election-timeout: "5000"
advertisedSubnets:
  - 10.10.0.0/16
  - "!10.10.255.10/32"
{{- end }}
```

Keep the existing comments with the settings. `RuntimeData.TalosVersion` is filled when TOPF
talks to the node (`apply`); offline it is empty and `talosVersion` from `topf.yaml` is used.

A plain swap to `EtcdMemberConfig` does not work before the upgrade: a 1.14 `talosctl` rejects
it (`"EtcdMemberConfig" "v1alpha1": not registered`).

Tested with the template in place:

- 1.14.8 render: the three control-plane configs are identical to today's.
- `topf apply --dry-run` against all seven running nodes: `no changes to apply`.
- 1.15.0 render: all seven valid.

Keep the 1.14 branch until rollback is no longer wanted: the
[config rollback](#rollback-after-the-first-115-config-apply) renders from it.

## What 1.15 changes for us

| Change | Evidence here | Effect and action |
|---|---|---|
| etcd moved to `EtcdCAConfig` and `EtcdMemberConfig` | Validation above | The config change. `.cluster.etcd` on a running node keeps working through the upgrade |
| containerd config version 4 | `all/20-cri-customization.yaml` sets `discard_unpacked_layers` under `plugins."io.containerd.cri.v1.images"`. Live CRI config is `version = 3` today | None expected: containerd 2.3.9 keeps that key in that plugin; only server sections moved. Verify after the first node |
| Image layers synced to disk (`syncfs`) | etcd shares `EPHEMERAL` with image layers on the control planes; milky-way is a VM; fluttershy and kerfuffle have a slow SATA `EPHEMERAL` (`topf.yaml`) | Slower pulls and more fsync latency possible. Keep the default (it prevents corrupt layers), watch etcd fsync latency, and keep the [fallback](#fallback-turn-the-layer-sync-off) ready |
| CRI waits for the TPM to be locked | The wait covers `STATE`, `EPHEMERAL` and TPM-encrypted volumes. No volume on the two nodes sampled (one control plane, one worker) is encrypted, and `talos/` configures no encryption | No expected effect. `u-longhorn` is not waited on. If a kubelet does not start, run `talosctl get pcrlockstatus` |
| `WorkloadResourceConfig` | Generated with `reserved.memory` 512Mi (control plane) and 384Mi (worker). Live kubelet `systemReserved.memory` is already the same | No change in allocatable. No `kubepods` limit. `all/27-oom.yaml` is unaffected |
| `trustdCheckExtKeyUsage` | 1.15 worker renders set it to `true`; 1.14 renders do not | A worker with it cannot refresh its certificate from a 1.14 trustd. Apply to workers only after all three control planes run 1.15 |
| KubePrism `readinessCheck` | Added to every 1.15 render | Takes effect on the first apply. Keep |
| `DiskSMARTConfig` | Added to every 1.15 render | Takes effect on the first apply. Keep |
| Kubelet image GC defaults 75/65 | `all/21-kubelet.yaml` sets 80/60 | Not applied to us |
| SELinux hides `/etc/kubernetes` from pods | Workers are permissive (`/sys/fs/selinux/enforce` = 0); the control planes boot `security=none` and have no SELinux filesystem | No effect |
| Components | Kernel 6.18.67 to 7.3.10, containerd 2.3.8 to 2.3.9, etcd 3.7.4 to 3.7.5, runc 1.6.1 | The kernel jump is the main unknown: i915 transcoding, Longhorn iSCSI, Cilium |
| Kubernetes 1.38.0 is the new default | Every image in the 1.15 render is v1.37.4; `scripts/talos-kubernetes-compat` passes (1.33 to 1.38) | See [keeping 1.38 out](#keeping-kubernetes-138-out) |
| New PKI key types | Apply only to new secrets or `rotate-ca` | Nothing changes on upgrade |
| `talosctl gen ca/crt/key` removed | No use of them in the repo | None |
| Talos API redaction for non-admin roles | tuppr and the etcd backup use `os:admin` | None |
| `ExtensionServiceConfig` mount-path rules, IPVS modules, Secure Boot lockdown | None configured: no such document, kube-proxy off, no Secure Boot images | None |

The `spegel` 0.8.3 behaviour against a version 4 containerd config was not verified. Check it on
the first node.

### Fallback: turn the layer sync off

Only if etcd fsync latency or image pulls get clearly worse. During the soak, patch only this
document onto the affected node. Do not use `talos:apply*` for it: TOPF renders for the running
version, so it would apply the whole 1.15 config with it.

```sh
talosctl -n <node> patch mc --mode no-reboot --patch @disable-sync-fs.yaml
```

```yaml
apiVersion: v1alpha1
kind: CRICustomizationConfig
name: disable-sync-fs
content: |
  [plugins."io.containerd.service.v1.diff-service"]
    sync_fs = false
```

Tested offline: the patch adds the document, changes nothing else, and the result validates on
1.15.0. Talos restarts the CRI on that node when it takes effect, so do one control plane at a time.
It is a live change and needs David's yes.

A 1.14 node has no such setting, so do not apply it before the upgrade, and remove it before a
downgrade. If it is to stay, add it to `talos/` before the first 1.15 apply, or that apply removes it.

To remove it, patch the same node with this (the same live-change rules apply):

```sh
talosctl -n <node> patch mc --mode no-reboot --patch @enable-sync-fs.yaml
```

```yaml
apiVersion: v1alpha1
kind: CRICustomizationConfig
name: disable-sync-fs
$patch: delete
```

Tested offline with the 1.15.0 `talosctl`: it removes that document and nothing else. It exits
cleanly when the document is not there, so check that it is gone. This prints `0`
and no secrets:

```sh
talosctl -n <node> get machineconfig v1alpha1 -o jsonpath='{.spec}' | grep -c disable-sync-fs
```

## PR 3667

It bumps `talosVersion`, the `TalosUpgrade` CR, `versions.env`, the `talosctl` pin, `mise.lock`
and the etcd backup job's `talosctl` image together, which is correct. It must not merge until:

1. The config change above is on `main`.
2. The [pre-checks](#pre-checks) pass and someone is watching. There is no maintenance window on
   the `TalosUpgrade`, so tuppr starts within minutes of the merge.
3. The four workers carry the two annotations and `check_ann` prints four `OK` lines (step 3 of
   [annotated workers](../runbooks/talos-1.15-annotated-workers.md), which has the rest of the
   merge conditions).

Its checks are green today and none of them renders `talos/`, so green does not mean safe.

## Rollout

### Keeping Kubernetes 1.38 out

[PR 3487](https://github.com/david-driscoll/home-operations/pull/3487) (Kubernetes 1.38.0) is
open. Once nodes run 1.15, nothing in the version checks would stop it. Do not merge it until
the Talos upgrade, soak and first config apply are done. Do not run `talos:upgrade-k8s*`.

### Pre-checks

- Config change merged; `mise run talos:diff` shows no changes. Every `talos:diff` and
  `talos:genconfig` run, and every task that depends on them, directly or through another task,
  writes all seven rendered machine configs, holding every cluster secret, into
  `talos/clusterconfig/`. Besides those two, these are `talos:validate-config`, `talos:reboot`,
  `talos:add-node`, `talos:apply`, `talos:apply-node`, `talos:rotate-ca`, `talos:upgrade`,
  `talos:upgrade-k8s`, `talos:upgrade-k8s-to` and `talos:upgrade-node`. Delete the renders after
  each run, passed or failed (this keeps `talosconfig`): `rm talos/clusterconfig/*.yaml`.
- Worker schematics. The four workers run a different schematic from the one git configures. With
  neither annotation, tuppr 0.5.18 refuses such a node and the whole plan parks in `Pending`; each
  worker needs `tuppr.home-operations.com/factory-url` and `tuppr.home-operations.com/schematic`
  (tested with tuppr's own code in a harness, not on the cluster). Some wrong values are not
  refused: the old schematic is kept, or a wrong image is installed. Follow steps 0 to 2 of
  [annotated workers](../runbooks/talos-1.15-annotated-workers.md), which has the commands and
  `check_ann`. Four `OK` lines from `check_ann` are a merge condition. Keep the annotations on
  during the rollout. That file's "Where this changes the upgrade plan" table is applied here; its
  line numbers refer to this plan as it was before.
- `mise run talos:preflight-upgrade` passes.
- `TalosUpgrade/talos` and `KubernetesUpgrade/kubernetes` are `Completed`.
- `talosctl -n <three control planes> etcd status` shows three members, one leader, no errors;
  `etcd alarm list` is empty. On 2026-12-31: healthy, 3.7.4, database about 330 MB of 4 GiB.
- No VolSync sync running, and no degraded **or faulted** Longhorn volume. tuppr's own check
  refuses both (`status.robustness != "degraded" && status.robustness != "faulted"`,
  [PR 3822](https://github.com/david-driscoll/home-operations/pull/3822)). This must print nothing:

  ```sh
  kubectl -n longhorn-system get volumes.longhorn.io -o json |
    jq -r '.items[] | select(.status.robustness | IN("degraded", "faulted")) | [.metadata.name, .status.robustness] | @tsv'
  ```

  On 2026-12-31: 121 healthy, 219 `unknown` (detached), none degraded or faulted.
- Every CNPG cluster is healthy with all instances ready
  (`kubectl get clusters.postgresql.cnpg.io -A`).
- Record the etcd WAL fsync p99 per control plane. On 2026-12-31, over one hour: milky-way 4 ms,
  othalla 29 ms, pegasus 28 ms. The worst 5-minute p99 in 20 hours: 7, 104 and 110 ms.
- Installer images exist. On 2026-12-31 `factory.talos.dev` served the v1.15.0 manifest for every
  node's schematic.
- Check <https://github.com/siderolabs/talos/releases> for a 1.15.x and read open 1.15 bugs,
  starting with [talos 15431](https://github.com/siderolabs/talos/issues/15431) (the reason for the
  hold at the top).
- Console access to the Proxmox VMs and physical access to the other nodes.
- Start outside 01:00-07:00 Eastern, when the downscaler has apps at zero.

### Fresh etcd snapshot

Take both, right before the merge. These are live actions and need David's yes.

First suspend tuppr, and remove the annotation once both are taken. A restore then comes back with
tuppr suspended, instead of tuppr acting on half-upgraded nodes.

Annotate the four workers **before** this snapshot. Its `suspend=snapshot` moves the plan to
`Pending`: that is expected, not a fault, so add no second suspend. After removing it, wait for
`Completed` again before merging.

```sh
kubectl annotate --field-manager=flux-client-side-apply talosupgrade talos \
  tuppr.home-operations.com/suspend=snapshot
```

**Every suspend in this plan uses this form, with the field manager.** Flux undoes what a plain
`kubectl annotate` adds, at its next reconcile of `tuppr-upgrades` (hourly, or on any new commit),
and tuppr would resume by itself
([Flux](https://fluxcd.io/flux/components/kustomize/kustomizations/#override)). To unsuspend:
`kubectl annotate talosupgrade talos tuppr.home-operations.com/suspend-`.

1. `talosctl -n <control plane> etcd snapshot <path>`, to a private directory outside the repo
   on durable storage, mode 0600. It holds every Secret, encrypted with the secretbox key.
2. Run the backup job once
   (`kubectl -n kube-system create job --from=cronjob/etcd-tasks-backup etcd-pre-1-15`) and
   confirm the restic snapshot is listed. The last nightly run succeeded on 2026-12-31.

Keep the local snapshot until the soak ends. It is the one to restore from: it needs no credential from
the cluster. Restoring a snapshot after the worker annotations have been removed brings them back,
and they pin the schematic again: remove them again.

Keep `talos/talsecret.sops.yaml` and the age key reachable without the cluster: a restore needs
them.

**The restic copy cannot be read with the cluster down unless its credentials are saved first.**
They come from OpenBao, which runs in this cluster. Before the merge, save the five values of the
`kube-system/talos-etcd-restic-keys` Secret in the private directory, mode 0600, and delete them
after the soak. Without them, bring up the standby OpenBao with
[Scenario B](../../bootstrap/RUNBOOK.md#scenario-b--break-glass-the-equestria-cluster-is-gone) and
read `apps/volsync/password` and `clusters/equestria/apps/volsync/garage` there. The repository is
the `etcd` prefix of the `volsync-equestria` bucket on the Dockge Garage cluster, which is outside
Kubernetes. If the saved endpoint does not resolve from where you are, use
`http://dockge-luna.<tailnet>:3900` from a tailnet machine. Then:

```sh
restic snapshots                                   # RESTIC_* and AWS_* from the saved values
restic restore <snapshot id> --target <private dir>   # the file is etcd.snapshot
```

Run `restic snapshots` once from outside the cluster before the merge, to prove the saved values
work. The restore itself was not tested.

### Node order

tuppr upgrades one node at a time (`parallelism: 1`), its own node first and then the rest
alphabetically. It re-sorts before each node, so the order shifts when its pod moves. Control
planes are never upgraded together.

On 2026-12-31 the tuppr pod is on milky-way, the control-plane VM and etcd leader. Prefer a
worker as the first node: restart the tuppr pod before the merge and check where it landed. A
restart does not guarantee it moves.

### Canary and checks between nodes

Before every node tuppr itself requires: all selected and control-plane nodes Ready, etcd
healthy, and our three health checks (VolSync idle, nodes Ready, no degraded or faulted Longhorn
volume). It does not look at CNPG.

For the first node, add a pause:

1. While it is upgrading, annotate the plan:
   `kubectl annotate --field-manager=flux-client-side-apply talosupgrade talos tuppr.home-operations.com/suspend=canary`.
   The running upgrade job finishes. tuppr then does nothing more, so the node stays cordoned.

   Keep this pause under 15 minutes from the reboot. Longhorn's
   `disable-scheduling-on-cordoned-node` is `true`, so while the node is cordoned its failed
   replicas are not reused: **degraded volumes are expected** and do not recover until the uncordon.
   Pods bound to the node (strict-local CNPG and Garage) stay Pending. After 20 minutes
   (`replica-replenishment-wait-interval`) Longhorn starts full rebuilds on other nodes. A faulted
   volume is never expected.
2. Check it:
   - `talosctl version`: v1.15.0; `talosctl get extensions`: same list as before. On an annotated
     worker the `schematic` entry changes; the extension names stay.
   - `talosctl read /etc/cri/conf.d/cri.toml`: `version = 4`, `discard_unpacked_layers = false`.
   - `talosctl logs cri` has no `Ignoring unknown key`; `talosctl dmesg` has no i915, iSCSI or
     driver errors.
   - The spegel and Cilium pods on the node are healthy.
3. Remove the annotation. tuppr records the node, uncordons it and continues once the degraded
   volumes are rebuilt.

After every node, rerun the Longhorn and CNPG pre-checks: nothing faulted, nothing degraded once
the rebuilds end, every CNPG instance back. tuppr does not wait for you, so for a real gate
annotate the plan again while each node upgrades, with the same time limit. Do that at least for
the control planes, and also check `etcd status` on all three and the
`etcd_disk_wal_fsync_duration_seconds` p99. After the first GPU node, play one transcode.

### Stop conditions

Suspend the plan (same annotation) and investigate if any of these happens:

- A node is not Ready 15 minutes after its reboot, or its extensions or disks are missing.
- etcd loses a member, has no stable leader, or raises an alarm.
- Any Longhorn volume is faulted, or one is still degraded an hour after its node was uncordoned.
- A CNPG cluster is not healthy again 15 minutes after the uncordon.
- The etcd WAL fsync 5-minute p99 stays above 200 ms for 15 minutes on any control plane (about
  twice the worst baseline value; a judgement, not an upstream limit).
- `TalosUpgradeStuck` or `TalosUpgradeFailed` fires.
- Errors from the new kernel or containerd on any upgraded node.

### Rollback: one node

1. Suspend the plan first, or tuppr upgrades the node again.
2. `kubectl drain <node> --ignore-daemonsets --delete-emptydir-data`. In the canary pause it is
   already drained.
3. Check that no volume has its only healthy replica on that node:

   ```sh
   kubectl -n longhorn-system get replicas.longhorn.io -o json | jq -r --arg n <node> '
     [.items[] | select(.spec.healthyAt != "" and .spec.failedAt == "")] | group_by(.spec.volumeName)[]
     | select(all(.[]; .spec.nodeID == $n)) | .[0].spec.volumeName'
   ```

   Single-replica (strict-local) volumes are always listed: their data stays on the disk, but they
   are down until the node returns. For any other volume, wait for its rebuild, or uncordon the
   node so it can.
4. `talosctl rollback -n <node>` boots the previous install. If the node does not answer, pick
   the previous boot entry on its console. A worker upgraded with the annotations also goes back
   to its old schematic, auditd on, not only the old version (code read).
5. Uncordon it once it is Ready. To keep it there while the plan resumes, annotate the Node
   `tuppr.home-operations.com/version=v1.14.8`. Once fixed, **removing that annotation alone does
   not bring the node back to 1.15**: tuppr 0.5.18 has it in `status.completedNodes`, skips it, and
   ignores Node updates. Remove it, then reset the unsuspended plan (a new version in the
   `TalosUpgrade` spec also resets it), and confirm with `talosctl version -n <node>`:

   ```sh
   kubectl annotate node <node> tuppr.home-operations.com/version-
   kubectl annotate --field-manager=flux-client-side-apply talosupgrade talos \
     tuppr.home-operations.com/reset=unpin
   ```

   On a worker, keep the two schematic annotations while the node is pinned and when unpinning, or
   the `reset` parks the whole plan.

This works only while the node's machine config is still the 1.14 one. After the first 1.15 apply,
put the 1.14 config back first ([below](#rollback-after-the-first-115-config-apply)).

A control plane that cannot be recovered is removed and rejoined: `talosctl etcd remove-member`,
then `reset` and `talos:add-node`. Never do that while another control plane is unhealthy.

### Rollback: the cluster

With etcd healthy and no 1.15 machine config applied yet, revert PR 3667 in git, in this order.
tuppr then moves the nodes back to 1.14.8, one at a time. This downgrade was not tested on the
cluster. Once a 1.15 config is applied, use the
[config rollback](#rollback-after-the-first-115-config-apply) instead.

1. Suspend the plan (the command under [Fresh etcd snapshot](#fresh-etcd-snapshot), with
   `suspend=stop`). If it is refused because a suspend annotation with another value is there, the
   plan is already suspended; leave it. The webhook refuses a spec change while a node is in flight
   and accepts it once the plan shows suspended (`Pending`), **even though the upgrade Job is still
   running**.
2. Wait until this prints `Pending | Controller suspended via annotation ...`:

   ```sh
   kubectl get talosupgrade talos -o jsonpath='{.status.phase} | {.status.message}{"\n"}'
   ```

   tuppr writes that only at the start of a later pass, so the pass that could create a Job is
   over. If it does not appear, do not go on. If you had unsuspended only minutes before this
   suspend, the message can be left over from the earlier one, until the running pass writes its
   first status: wait ten minutes (a margin, not a tuppr setting) and read it again.
3. Then wait until `kubectl -n system-upgrade get jobs` prints `No resources found`. A finished Job
   is deleted after 5 minutes. Do not skip step 2: an empty Job list right after the suspend proves
   nothing, because tuppr creates the Job at the end of a pass that can spend many minutes
   pre-pulling or draining, and a suspend set during that pass does not stop it (Neo ran it and
   Morpheus reproduced it, both in a harness of tuppr 0.5.18's reconciler with a simulated Talos
   API, not on the cluster: no Job at the suspend, then the node cordoned and a v1.15.0 Job). Neo
   unsuspended a reverted plan with the Job still there, in his harness: tuppr waited for v1.14.8
   from a v1.15.0 node, after 30 minutes the plan was `Failed`, the node stayed cordoned on v1.15.0
   and nothing else was downgraded. With the Job gone first, the revert completed normally.
4. Merge the revert, then wait until this prints `v1.14.8`:

   ```sh
   kubectl get talosupgrade talos -o jsonpath='{.spec.talos.version}{"\n"}'
   ```

5. Unsuspend: `kubectl annotate talosupgrade talos tuppr.home-operations.com/suspend-`.
   **Without this no node is downgraded.**

Upgraded workers come back as v1.14.8 with auditd still off. Keep the annotations on workers never
upgraded if you will retry.

If the plan did go `Failed` that way: once no Job is left, this reset clears the failure so tuppr
checks every node again (code: `handleResetAnnotation`; Neo ran it on the stranded node in his
harness and it worked; **not run live**). It refuses like the suspend command.

```sh
kubectl annotate --field-manager=flux-client-side-apply talosupgrade talos \
  tuppr.home-operations.com/reset=revert
```

#### Rollback after the first 1.15 config apply

**Not tested on a 1.15 node.** The repo tasks cannot do this: TOPF renders for the version the node
runs, so `talos:apply*` always sends a 1.15 config to a 1.15 node. And the order matters:
merging the revert with tuppr active starts downgrading nodes that still have a config 1.14
cannot read.

If the Talos CA was already rotated to ML-DSA, rotate it back with `--with-pqc=false` first.

1. Suspend tuppr and wait, as in steps 1 to 3 of [Rollback: the cluster](#rollback-the-cluster):
   suspend, wait for the plan's `Controller suspended via annotation` message, then wait for no
   Jobs. All seven nodes run 1.15.0 and have soaked by now, so no upgrade Job should be in flight.
   The waits were run in Neo's harness for the cluster revert only, not for this section. tuppr
   ignores the merge in step 4 until step 5.
2. Render the 1.14 config offline. Use a worktree at the commit just before the PR 3667 merge: it
   has `talosVersion: v1.14.8`, the 1.14 branch of the etcd template and the 1.14.8 `talosctl`.

   ```sh
   git worktree add --detach <private dir>/talos-1.14 <PR 3667 merge>^
   cd <private dir>/talos-1.14 && mise trust && mise run talos:validate-config
   ```

   A new worktree has no `age.key`. Unless the shell already provides the key (the agentboard pod
   does), first set `SOPS_AGE_KEY_FILE` to the key's absolute path, or set `SOPS_AGE_KEY_CMD`.

   The seven configs are in its `talos/clusterconfig/`, and they hold every cluster secret. If
   anything else under `talos/` changed since, including `talsecret.sops.yaml`, copy that in first.
   Delete them (`rm talos/clusterconfig/*.yaml`) once step 3 is done, or if you abandon the
   rollback.
3. Apply them with `talosctl`, one node at a time, **workers before control planes** (a worker with
   `trustdCheckExtKeyUsage` cannot renew its certificate from a 1.14 trustd). Read the dry run
   before each:

   ```sh
   talosctl -n <ip> -e <ip> apply-config -f talos/clusterconfig/<host>.yaml --mode no-reboot --dry-run
   talosctl -n <ip> -e <ip> apply-config -f talos/clusterconfig/<host>.yaml --mode no-reboot
   ```

   The dry run should show only the [1.15 documents](#the-first-apply-after-the-upgrade) going
   away. Check etcd after each control plane; it restarts.
4. When all seven are done, merge the revert of PR 3667, then wait until this prints `v1.14.8`:

   ```sh
   kubectl get talosupgrade talos -o jsonpath='{.spec.talos.version}{"\n"}'
   ```

5. Unsuspend: `kubectl annotate talosupgrade talos tuppr.home-operations.com/suspend-`. tuppr
   downgrades the nodes. For a single node, use the one-node rollback instead of steps 4 and 5, and
   keep tuppr suspended until it is resolved.
6. Delete the worktree.

What was tested, on 2026-12-31: the offline 1.14.8 render of all seven nodes validates with the
1.15.0 `talosctl`, and `apply-config --dry-run` of it reports no changes on today's 1.14.8 nodes.

#### With etcd lost

Only when quorum cannot be regained. Not tested here. It follows
[Talos disaster recovery](https://docs.siderolabs.com/talos/v1.15/build-and-extend-talos/cluster-operations-and-maintenance/disaster-recovery).

1. **Revert PR 3667 in git first.** After the restore, Flux applies whatever `main` says, and with
   1.15.0 there tuppr starts the rollout again. If a 1.15 config was applied, keep tuppr suspended
   after the restore until steps 2 and 3 of the config rollback are done.
2. Copy the database off **every** control plane before wiping anything. It may be newer than the
   snapshot, and the wipe destroys it:

   ```sh
   talosctl -n <cp> cp /var/lib/etcd/member/snap/db <private dir>/<cp>/
   ```

3. Wipe `EPHEMERAL` on **all three** control planes, not only the broken ones: a member left with
   its old data does not join the recovered cluster.
   (`talosctl -n <cp> reset --graceful=false --reboot --system-labels-to-wipe=EPHEMERAL`.) This
   removes `/var`, but not the Longhorn data: `/var/mnt/longhorn` is its own volume (`u-longhorn`).
4. When all three show `joining` (`talosctl get etcdmembershipstatus`), run
   `talosctl -n <one> bootstrap --recover-from=<snapshot>`. For a `db` file copied in step 2, add
   `--recover-skip-hash-check`; such a copy may be inconsistent, so prefer the snapshot.
5. As soon as the API answers, check that the `TalosUpgrade` is suspended, and suspend it if not.
   Suspend `KubernetesUpgrade/kubernetes` too.
6. The restore does not raise the etcd revision, so running clients can silently miss changes
   ([talos 15440](https://github.com/siderolabs/talos/issues/15440)). Restart kubelets, Cilium
   and controllers afterwards, or prepare the snapshot with `etcdutl snapshot restore
   --bump-revision --mark-compacted` as that issue describes (not tested here).
7. **Check storage before trusting any app.** The Longhorn volume, replica and engine objects go
   back to the snapshot too, while the data on disk did not. Replicas created since are orphaned
   on disk, and deleted ones are listed again. Scale down whatever uses a volume that is not
   healthy, and before scaling back up check:
   - no faulted volume, and no degraded one. Where replicas changed after the snapshot, the
     restored objects cannot say which copy is newest: check the app's data, or restore it from
     its own backup;
   - `kubectl -n longhorn-system get orphans.longhorn.io`: delete none until every app is checked;
   - each CNPG cluster is healthy, its primary is the instance with the highest timeline on disk
     (the restored object may name an older primary), and the replicas stream from it.
8. Unsuspend tuppr last. **Removing the suspend annotation alone does nothing**: the restored
   `TalosUpgrade` has every node in `status.completedNodes`, the revert leaves its spec unchanged,
   and tuppr 0.5.18 skips completed nodes without reading their version. Reset the status in the
   same command (`TalosUpgrade` is cluster-scoped, so no namespace):

   ```sh
   kubectl annotate --field-manager=flux-client-side-apply talosupgrade talos \
     tuppr.home-operations.com/reset=restore tuppr.home-operations.com/suspend-
   ```

   tuppr then removes the `reset` annotation, checks every node and moves any still on 1.15 back to
   1.14.8. Check that with `talosctl version` on all seven, not with the plan's `Completed`. Unsuspend
   `KubernetesUpgrade/kubernetes` after that.

   The etcd restore is safe with annotated workers, but a worker moved back to v1.14.8 gets the
   auditd-off schematic.

### What cannot be rolled back

- Writes made after the snapshot, if etcd is restored from it.
- Volume data. An etcd snapshot holds none of it, and a restore puts the Longhorn and CNPG objects
  back to the snapshot while the data on disk stays as it is. The two can disagree
  ([check them](#with-etcd-lost)).
- A 1.15 machine config read by a 1.14 node. It has to be replaced before the downgrade.
- Later, an ML-DSA Talos CA: no node can go below 1.15 until it is rotated back with
  `--with-pqc=false`.
- A rotated-out CA. Going back means another rotation.

## The first apply after the upgrade

Only when all seven nodes run 1.15.0, have soaked (suggest one week) and rollback is no longer
wanted. `mise run talos:diff` first (then delete the renders, as in the
[pre-checks](#pre-checks); the same after each apply). Expect `EtcdCAConfig`,
`EtcdMemberConfig` (control planes),
`DiskSMARTConfig`, `WorkloadResourceConfig`, KubePrism `readinessCheck`, and
`trustdCheckExtKeyUsage` (workers).

Apply with `talos:apply-node`, control planes first, one at a time, checking etcd between: etcd
is now restarted when its configuration changes. Watch the kubelet after each apply.

## Keys today

Read from the running machine config on 2026-12-31; only certificates and public key sizes were
printed. The three control planes agree, and each CA matches `talsecret.sops.yaml`.

| CA or key | Type today | Expires | 1.15 rotation gives |
|---|---|---|---|
| Talos API CA | Ed25519 | 2035-04-08 | ECDSA P-384, or ML-DSA-65 with `--with-pqc` |
| etcd CA | ECDSA P-256 | 2035-04-08 | ECDSA P-384 |
| Kubernetes CA | ECDSA P-256 | 2035-04-08 | ECDSA P-384 |
| Aggregator (front-proxy) CA | ECDSA P-256 | 2035-04-08 | not rotated by `rotate-ca` |
| Service account key | RSA 4096 | none | not rotated by `rotate-ca` |

Key exchange is already post-quantum hybrid: the Talos API, the Kubernetes API and etcd each
negotiate `X25519MLKEM768`. What is left is authentication, which a future quantum computer could
forge but cannot attack retroactively.

### The leaked `talosconfig` of 2026-08-17

**None of the seven equestria nodes accepts it.** Only the CA certificate was extracted from the blob in git
history; the credential was not used.

| | SHA-256 fingerprint starts |
|---|---|
| CA inside the leaked file | `84:2F:47:42` |
| Issuing Talos CA on all seven nodes | `33:85:01:D8` |

No node lists an accepted Talos API CA (`.machine.acceptedCAs`, read with the
[`ca_state` check](#talos-api-ca-rotation) on all seven on 2026-12-31), so the leaked client
certificate chains to nothing the Talos API trusts. The leaked CA was created on 2026-03-09 and equestria's on 2025-04-10: the file belongs to a
different secrets bundle, not to an earlier CA of this cluster. The runbook's statement that the
certificate grants full control does not hold for equestria and should be corrected. This says
nothing about machines outside these seven. For equestria, rotating the Talos CA is routine
hygiene, not incident response.

## Rotate or leave

| CA or key | Recommendation | Why |
|---|---|---|
| Talos API CA | **Rotate to ML-DSA-65** | The only PKI with a post-quantum option; reversible while the nodes stay on 1.15 |
| etcd CA | Leave | No post-quantum option; restarts etcd and kube-apiserver twice per control plane; P-384 handshakes cost more |
| Kubernetes CA | Leave | No post-quantum option; every kubeconfig and pod trust bundle changes; [talos 14859](https://github.com/siderolabs/talos/issues/14859) (rotation can hang) is open |
| Aggregator CA, service account key | Leave | Not covered by `rotate-ca`; nothing gained |
| etcd secretbox key | Leave | Symmetric |

Which to rotate is David's call. Steps for the two optional ones are
[at the end](#optional-etcd-and-kubernetes-ca).

### P-384 or ML-DSA-65 for the Talos API

| | ECDSA P-384 | ML-DSA-65 |
|---|---|---|
| Post-quantum | No | Yes |
| CA certificate, PEM | under 1 KiB | about 7.5 KiB; adds about 9 KiB to each machine config |
| Client needs | TLS 1.2 or later | TLS 1.3 and Go 1.27+ |
| Go back | another rotation | `--with-pqc=false`; required before any downgrade below 1.15 |

Recommendation: ML-DSA-65, once. P-384 first would mean two rotations. Choose P-384 only if a
client below cannot be moved.

| Talos API client | State | Needed |
|---|---|---|
| `apid` and `trustd` on every node | 1.14.8 | 1.15.0 on all seven; `rotate-ca` checks this |
| `talosctl` (paseo pod, any workstation) | pinned 1.14.8 (Go 1.26) | 1.15.0 (Go 1.27.5), PR 3667. **Any copy outside mise must be updated by hand** |
| TOPF | 0.7.0, `go 1.27.0`, Talos 1.15.0 | ready |
| tuppr controller | 0.5.18, `go 1.27.0`, Talos machinery 1.15.0 | ready |
| tuppr upgrade job | `talosctl` tagged with the node's current version | ready once nodes are 1.15 |
| etcd backup job (`etcd-tasks-backup`) | `talosctl` 1.14.8 | 1.15.0, PR 3667 |
| In-cluster `talos.dev` ServiceAccounts (`tuppr-talosconfig`, `etcd-talos`) | minted by Talos | re-minted when the CA changes; check both after |

No other Talos API client was found in the repo. Whether anyone keeps a `talosconfig` elsewhere
is a question for David before the rotation.

## Talos API CA rotation

Prerequisites: all nodes on 1.15.0; first apply done and `talos:diff` clean; tuppr idle;
all nodes Ready; rotation task and runbook fixed; console access; fresh etcd
snapshot; a copy of `talsecret.sops.yaml` and of the current `talosconfig` in a private
directory outside the repo. One rotation at a time, and nothing else changing. Delete the renders
after each `talos:diff`, as in the [pre-checks](#pre-checks).

"tuppr idle" means both plans are `Completed`, which is what `topf_tuppr_idle` checks. Do **not**
suspend them: a suspended plan is `Pending`, and the check refuses it. A completed plan does nothing
until its version changes or a node is on another version, so merge no Talos or Kubernetes version
PR until the rotation is finished.

**Every `rotate-ca` run prints the cluster's current, live CA private key**, and the new one. This
includes the dry run, and all three PKIs (Talos, Kubernetes, etcd); the Talos one also prints a new
admin `talosconfig`. In a dry run only the *new* CA is a throwaway. Whoever has the output owns the
cluster. Run it on a person's terminal, never in an agent session, CI or a logged pipeline, and
never paste or attach any of it. Every step below is a live action needing David's yes.

0. **Record the CA of each node.** Use this throughout. It prints fingerprints only:

   ```sh
   ca_state() {  # ca_state <talosconfig> <ip>...
     local tc="$1" n role crt; shift
     for n in "$@"; do
       echo "== $n"
       talosctl --talosconfig "$tc" -n "$n" -e "$n" get machineconfig v1alpha1 -o jsonpath='{.spec}' |
         yq 'select(.kind == null) | .machine |
           ((.ca.crt | "issuing " + .), (.acceptedCAs // [] | .[].crt | "accepted " + .))' |
         while read -r role crt; do
           echo "$role $(base64 -d <<<"$crt" | openssl x509 -noout -fingerprint -sha256 | cut -d= -f2)"
         done
     done
   }
   ```

   Keep the outer parentheses: without them `yq` prints the issuing CA and silently drops every
   accepted one, which reads as clean. Tested on a generated config with two accepted CAs (one
   `issuing` and two `accepted` lines), and before any use of it, test a changed version the same way.
   Run in this form on all seven nodes on 2026-12-31, it gave one `issuing` line each, the same CA
   (`33:85:01:D8`), and no `accepted` line.
   No output for a node means it was not read, not that it is clean.
1. **Dry run** (`--dry-run` defaults to true, `--kubernetes` also defaults to true, so name it):

   ```sh
   talosctl -n <control plane> rotate-ca --talos=true --kubernetes=false --with-pqc
   ```

   Its topology must list **3 control planes and 4 workers**. A node that is missing keeps the old
   CA and is cut off, so stop if the count is wrong. That list is all the dry run proves: it prints
   `OK (dry-run)` for each node without contacting it, and checks neither connectivity nor
   versions. Check those yourself: `talosctl version` against all seven says v1.15.0.

2. **Execute**, keeping the output. `--output` is written only after the whole rotation succeeds, so
   if it stops, the printed text is the only copy of the new `talosconfig`:

   ```sh
   set -o pipefail; umask 077
   talosctl -n <control plane> rotate-ca --dry-run=false --talos=true --kubernetes=false \
     --with-pqc --output <private dir>/talosconfig 2>&1 | tee <private dir>/rotate.log
   ```

   `rotate.log` holds both CA private keys. Keep it mode 0600 and delete it in step 6. Then run
   `ca_state` with the new file: all seven nodes issue the new CA, and **no node lists an accepted
   CA**.

3. **Update `talsecret.sops.yaml`** from a control plane, without copying from the terminal.
   `.machine.ca.crt` and `.key` have the same encoding as `certs.os.crt` and `.key`. Only control
   planes have the key; a worker's is empty. This stops on an empty value or a failed read, and
   compares what was written with the node:

   ```sh
   ( set -euo pipefail
     file=talos/talsecret.sops.yaml
     for f in crt key; do
       v="$(talosctl --talosconfig <private dir>/talosconfig -n <cp> -e <cp> \
             get machineconfig v1alpha1 -o jsonpath='{.spec}' |
             F="$f" yq -r 'select(.kind == null) | .machine.ca[strenv(F)] // ""')"
       [ -n "$v" ] || { echo "no $f on the node, stop" >&2; exit 1; }
       path="[\"certs\"][\"os\"][\"$f\"]"
       printf '%s' "$v" | jq -Rs . | sops set --value-stdin "$file" "$path"
       [ "$(sops -d --extract "$path" "$file")" = "$v" ] || { echo "$f does not match, stop" >&2; exit 1; }
     done
     echo "crt and key match the node" )
   ```

   Before committing, compare the fingerprint in the file with the issuing CA `ca_state` shows:

   ```sh
   sops -d --extract '["certs"]["os"]["crt"]' talos/talsecret.sops.yaml |
     base64 -d | openssl x509 -noout -fingerprint -sha256
   ```

   The loop was tested on a throwaway file, including the empty and failed cases. If it stops
   midway, restore the file with `git checkout` and start this step again.

   Commit it through a PR. Until it is on the checkout you apply from, run no `talos:apply*`.
4. **Check the render:** `mise run talos:diff` shows no change on any node. Then
   `rm talos/clusterconfig/*.yaml`.
5. **Redistribute:** `mise run talos:genconfig` mints a new `talosconfig`; hand it to each
   holder, then `rm talos/clusterconfig/*.yaml`. Confirm `tuppr-talosconfig` and `etcd-talos` were
   re-minted, then run the etcd backup job once.
6. **Prove the old CA is rejected.** The old `talosconfig` unchanged proves nothing: it fails
   because it no longer trusts the server. Build a test file with the **new** `ca` and the
   **old** `crt` and `key`, in the private directory:

   ```sh
   talosctl --talosconfig <private dir>/old-client-new-ca -n <cp> -e <cp> version   # must fail: bad or unknown certificate
   ```

   Run it against a control plane and a worker. The gate is both this **and** `ca_state` showing no
   accepted CA on **all seven** nodes. Then delete the old files, `rotate.log` and the saved
   `talosconfig`s. Do not run this with the leaked file.
7. **If it stops halfway**, follow [the next section](#if-the-rotation-stops-halfway).

### If the rotation stops halfway

Do not rerun it blindly: a new run generates a third CA. Suspend tuppr now, because this can take a
while, and unsuspend it at the end. Do not run `talos:apply*`.

**A client that works.** Take the new `talosconfig` from `rotate.log` (printed under
`Generating new talosconfig`). Nodes that were already swapped present a certificate from the new
CA, and the others one from the old, so make a file that trusts both:

```sh
umask 077; cp <private dir>/new-talosconfig <private dir>/both
CA="$( { yq '.contexts[].ca' <private dir>/old-talosconfig | base64 -d; echo
         yq '.contexts[].ca' <private dir>/new-talosconfig | base64 -d; } | base64 -w0)" \
  yq -i '.contexts[].ca = strenv(CA)' <private dir>/both
```

A two-CA file was tested against a live node. Always pass `-n <ip> -e <ip>`, so no node has to
proxy to one on the other CA.

| Phase it stopped in | `ca_state` on the nodes | Client certificate accepted |
|---|---|---|
| 1. New CA added as accepted | Issuing old; some accept new | Old on all; new only where it is accepted |
| 2. New CA becomes issuer | Some issue new and accept old; the rest issue old and accept new | Old and new |
| 3. Old CA removed | All issue new; some still accept old | New on all; old only where it is accepted |

In phase 1 the unmodified old `talosconfig` is enough. In phases 2 and 3 use `both`.

If `rotate.log` is lost: in phases 1 and 2 the old client certificate still works, and the new CA
certificate and key can be read from the machine config of a swapped **control plane** (workers have
only the certificate). In phase 3, with no node left that accepts the old CA, the remaining ways in
are the in-cluster `os:admin` credential that Talos re-mints (`kube-system/etcd-talos`; not tested)
and the console.

**Clearing `acceptedCAs`.** Only this patch works:

```yaml
# clear-accepted.yaml
machine:
  acceptedCAs:
    $patch: delete
```

It clears the **whole list**; one entry cannot be removed. Tested offline with the 1.15.0 `talosctl`:

- `acceptedCAs: []` and `acceptedCAs: null` exit cleanly and **remove nothing**.
- `$patch: delete` on a list entry fails (`lookup failed`).
- A JSON6902 `remove` is rejected: not supported for multi-document config.
- Lists are appended on merge, so patching a CA in twice lists it twice. That is harmless, and the
  patch above clears both.

So never trust the exit code. Run `ca_state` after each patch.

**Phase 1: go back.** With the old `talosconfig`, on every node:

```sh
talosctl --talosconfig <private dir>/old-talosconfig -n <ip> -e <ip> patch mc --mode no-reboot --patch @clear-accepted.yaml
```

Check that all seven issue the old CA and accept none. Unsuspend tuppr, wait for `Completed`, and
start over from step 1.

**Phase 2: finish.** First check that every node not yet swapped accepts the new CA; if one does
not, add it (`machine: {acceptedCAs: [{crt: <new crt>}]}`). Then patch each node that still issues
the old CA, control planes first. Values are the base64 strings as they appear in the machine
config. The control-plane file holds the CA key: mode 0600, private directory.

```yaml
# swap-control-plane.yaml
machine:
  ca:
    crt: <new crt>
    key: <new key>
  acceptedCAs:
    - crt: <old crt>
```

```yaml
# swap-worker.yaml: never put the key on a worker
machine:
  ca:
    crt: <new crt>
  acceptedCAs:
    - crt: <old crt>
```

Take `<new crt>` and `<new key>` from a swapped control plane, or from `New Talos CA` in
`rotate.log`; `<old crt>` is `certs.os.crt` in the saved `talsecret.sops.yaml`. When all seven issue
the new CA and `talosctl version` works against each with `both`, go on to phase 3. The swap files
were tested offline and validate; the sequence was not run on a cluster.

**Phase 3: finish.** On every node that still accepts a CA, apply `clear-accepted.yaml` with `both`.
Do not start this while any node still issues the old CA.

Then, in every case: `ca_state` shows one issuing CA and no accepted CA on all seven, and
`talsecret.sops.yaml` matches it (step 3) before any apply. Continue from step 3 if the new CA won.

### Optional: etcd and Kubernetes CA

Only if David chooses them. Each is its own change, after the Talos one. The private-key warning,
the captured output and the halfway rules above apply to both: these runs also print the live CA
key, dry run included.

**etcd** (needs the applied `EtcdCAConfig`):

1. Dry run: `talosctl -n <cp> rotate-ca --talos=false --kubernetes=false --etcd=true`.
2. Execute with `--dry-run=false`.
3. Write `.issuingCA.cert` and `.key` of `EtcdCAConfig`, base64-encoded, to
   `certs.etcd.crt` and `.key` with `sops set --value-stdin`.
4. No client credential to hand out. Check `etcd status`, the defrag job and `talos:diff` (then
   delete the renders).
5. Old CA rejected: every node lists no `acceptedCAs` for etcd, and an etcd client certificate
   saved before the rotation fails against port 2379.
6. Halfway: the release notes say it can be interrupted safely and started over.

**Kubernetes:**

1. Dry run: `talosctl -n <cp> rotate-ca --talos=false --kubernetes=true`.
2. Execute with `--dry-run=false`.
3. Write `.issuingCA` of `KubeAPIServerCAConfig` to `certs.k8s`, as above.
4. Redistribute. equestria is the only Kubernetes cluster, so nothing else is affected; the other
   hosts run Docker.
   - `talosctl kubeconfig` for every holder. Restart pods that cache the CA.
   - **Authentik pins the CA.** `outpostKubeConfig` in `stacks/system/applications.ts` puts the
     cluster's `ca.crt` in the kubeconfig of Authentik's Kubernetes service connection, with TLS
     verification on. From the swap until it is refreshed, Authentik cannot manage the outpost; the
     running outpost keeps serving. The `system` Stack re-reads the CA on its 10-minute resync.
     Check that a run after the rotation succeeded and that the service connection is healthy. If
     it was not refreshed, run `pulumi preview` and `pulumi up` on `system`, which needs David's yes.
     Check again after the old CA is removed.
   - OpenBao's `kubernetes` auth mount for equestria was written by
     `bootstrap/openbao/equestria-init.sh` with no pinned CA, so it uses its pod's CA bundle.
     Confirm that ESO logins succeed; restart the OpenBao pods one at a time if they do not.
     `components/openbao/clusterAuth.ts` does pin a CA, but no stack uses it today. If one does by
     then, it needs a `pulumi up` too.
   - The kubeconfigs the other stacks use go through the tailnet proxy and carry no cluster CA.
5. Old CA rejected: the old kubeconfig, with its CA data replaced by the new CA, gets an
   authentication error.
6. Halfway: see talos 14859 for the hang; the same patch-by-hand approach applies.

## Rotation task and runbook gaps

Checked `.config/mise/tasks/talos/rotate-ca` and `docs/runbooks/talos-ca-rotation.md` against
the 1.15.0 `talosctl` source.

Task:

- No `--with-pqc`, and no way to choose etcd or Kubernetes.
- **Runs a dry run automatically, before it asks anything, and that prints the live CA private key.**
  Warn and ask before the dry run, and refuse to run without a terminal.
- Does not check the topology count (3 control planes, 4 workers) or the version of each node.
- No tuppr-idle check. Add `topf_tuppr_idle` as it is, before the dry run. The plans must be
  `Completed`, not suspended.
- Writes the new `talosconfig` into `talos/` (gitignored, but in the checkout), and only on success.
  Pass `--output` and capture the output, both in a private directory.
- Tells the operator to `talosctl config merge`; `TALOSCONFIG` here is the generated file, so
  `talos:genconfig` is the right way to replace it.
- Depends on `talos:validate-config`, which fails on 1.15 until the config change lands.

Runbook:

- Written for 1.13.8. Add the 1.15 key types, `--with-pqc` and `--etcd`.
- The step 6 test (old `talosconfig` must fail) passes even if the server still accepts the old
  client certificate. Use the new-CA, old-client file above.
- Says the output has the new CA key. It has the live one too, in the dry run as well.
- Correct the leaked-credential statement (see [above](#the-leaked-talosconfig-of-2026-08-17)).
- Replace "copy the key from the output" with the `sops set --value-stdin` step and its checks.
- Its `grep acceptedCAs` check covers one node. Check all seven.
- Add the [halfway recovery](#if-the-rotation-stops-halfway), with the only patch that clears `acceptedCAs`.

Outside rotation, Flux reverts the tuppr suspend in two more places. Fix both:

- `docs/runbooks/talos-topf-cutover.md` suspends with a plain `kubectl annotate`; add
  `--field-manager=flux-client-side-apply`.
- `.config/mise/tasks/talos/upgrade-node` asks to suspend the `TalosUpgrade` first but gives no
  command; give that form.

## Not verified

- The upgrade, rollback, restore and rotations themselves. Nothing was run against the cluster
  beyond reads and dry-run applies. The patches were tested on generated configs only.
- The 1.14 config on a 1.15 node, and the 1.15 to 1.14 downgrade.
- Restoring the restic copy, and Longhorn and CNPG after an etcd restore.
- Kernel 7.3 with our i915, Longhorn 1.13.1 and Cilium 1.20.6; spegel with containerd config
  version 4.
- A `talosctl` or `talosconfig` held outside this repo.
