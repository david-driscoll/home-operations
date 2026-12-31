# Talos 1.15.0 upgrade, then the PKI key types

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

Remove the 1.14 branch once all nodes are on 1.15 and rollback is no longer wanted.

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

Only if etcd fsync latency or image pulls get clearly worse. It goes in `talos/all/` or
`talos/control-plane/`, and needs a config apply:

```yaml
apiVersion: v1alpha1
kind: CRICustomizationConfig
name: disable-sync-fs
content: |
  [plugins."io.containerd.service.v1.diff-service"]
    sync_fs = false
```

A 1.14 node has no such setting, so do not apply it before the upgrade.

## PR 3667

It bumps `talosVersion`, the `TalosUpgrade` CR, `versions.env`, the `talosctl` pin, `mise.lock`
and the etcd backup job's `talosctl` image together, which is correct. It must not merge until:

1. The config change above is on `main`.
2. The [pre-checks](#pre-checks) pass and someone is watching. There is no maintenance window on
   the `TalosUpgrade`, so tuppr starts within minutes of the merge.

Its checks are green today and none of them renders `talos/`, so green does not mean safe.

## Rollout

### Keeping Kubernetes 1.38 out

[PR 3487](https://github.com/david-driscoll/home-operations/pull/3487) (Kubernetes 1.38.0) is
open. Once nodes run 1.15, nothing in the version checks would stop it. Do not merge it until
the Talos upgrade, soak and first config apply are done. Do not run `talos:upgrade-k8s*`.

### Pre-checks

- Config change merged; `mise run talos:diff` shows no changes.
- `mise run talos:preflight-upgrade` passes.
- `TalosUpgrade/talos` and `KubernetesUpgrade/kubernetes` are `Completed`.
- `talosctl -n <three control planes> etcd status` shows three members, one leader, no errors;
  `etcd alarm list` is empty. On 2026-12-31: healthy, 3.7.4, database about 330 MB of 4 GiB.
- No degraded Longhorn volume, no VolSync sync running.
- Installer images exist. On 2026-12-31 `factory.talos.dev` served the v1.15.0 manifest for every
  node's schematic.
- Check <https://github.com/siderolabs/talos/releases> for a 1.15.x and read open 1.15 bugs.
- Console access to the Proxmox VMs and physical access to the other nodes.
- Start outside 01:00-07:00 Eastern, when the downscaler has apps at zero.

### Fresh etcd snapshot

Take both, right before the merge. These are live actions and need David's yes.

1. `talosctl -n <control plane> etcd snapshot <path>`, to a private directory outside the repo
   on durable storage, mode 0600. It holds every Secret, encrypted with the secretbox key.
2. Run the backup job once
   (`kubectl -n kube-system create job --from=cronjob/etcd-tasks-backup etcd-pre-1-15`) and
   confirm the restic snapshot is listed. The last nightly run succeeded on 2026-12-31.

Keep `talos/talsecret.sops.yaml` and the age key reachable without the cluster: a restore needs
them.

### Node order

tuppr upgrades one node at a time (`parallelism: 1`), its own node first and then the rest
alphabetically. It re-sorts before each node, so the order shifts when its pod moves. Control
planes are never upgraded together.

On 2026-12-31 the tuppr pod is on milky-way, the control-plane VM and etcd leader. Prefer a
worker as the first node: restart the tuppr pod before the merge and check where it landed. A
restart does not guarantee it moves.

### Canary and checks between nodes

Before every node tuppr itself requires: all selected and control-plane nodes Ready, etcd
healthy, and our three health checks (VolSync idle, nodes Ready, no degraded Longhorn volume).

For the first node, add a pause:

1. While it is upgrading, annotate the plan:
   `kubectl annotate talosupgrade talos tuppr.home-operations.com/suspend=canary`.
   The running upgrade job finishes. tuppr then does nothing more, so the node stays cordoned.
2. Check it:
   - `talosctl version`: v1.15.0; `talosctl get extensions`: same list as before.
   - `talosctl read /etc/cri/conf.d/cri.toml`: `version = 4`, `discard_unpacked_layers = false`.
   - `talosctl logs cri` has no `Ignoring unknown key`; `talosctl dmesg` has no i915, iSCSI or
     driver errors.
   - The spegel and Cilium pods on the node are healthy.
3. Remove the annotation. tuppr records the node, uncordons it and continues.

After each later control plane, also check `etcd status` on all three and the
`etcd_disk_wal_fsync_duration_seconds` p99. After the first GPU node, play one transcode.

### Stop conditions

Suspend the plan (same annotation) and investigate if any of these happens:

- A node is not Ready 15 minutes after its reboot, or its extensions or disks are missing.
- etcd loses a member, has no stable leader, or raises an alarm.
- Longhorn volumes stay degraded or go faulted.
- `TalosUpgradeStuck` or `TalosUpgradeFailed` fires.
- Errors from the new kernel or containerd on any upgraded node.

### Rollback: one node

1. Suspend the plan first, or tuppr upgrades the node again.
2. `talosctl rollback -n <node>` boots the previous install. If the node does not answer, pick
   the previous boot entry on its console.
3. To keep it there while the plan resumes, annotate the Node
   `tuppr.home-operations.com/version=v1.14.8`, and remove that once fixed.

This works only while the node's machine config is still the 1.14 one. After the first apply,
restore the 1.14 config (the 1.14 render) before rolling back.

A control plane that cannot be recovered is removed and rejoined: `talosctl etcd remove-member`,
then `reset` and `talos:add-node`. Never do that while another control plane is unhealthy.

### Rollback: the cluster

With etcd healthy, revert PR 3667 in git. tuppr then moves the nodes back to 1.14.8. Roll back
any 1.15 machine config first, workers before control planes (`trustdCheckExtKeyUsage`). This
downgrade path was not tested.

With etcd lost, follow
[Talos disaster recovery](https://docs.siderolabs.com/talos/v1.15/build-and-extend-talos/cluster-operations-and-maintenance/disaster-recovery):

1. Suspend both upgrade plans if the API is up.
2. Wipe `EPHEMERAL` on each broken control plane
   (`talosctl reset --graceful=false --reboot --system-labels-to-wipe=EPHEMERAL`). This removes
   everything under `/var` on that node.
3. When all three show `joining` (`talosctl get etcdmembershipstatus`), run
   `talosctl -n <one> bootstrap --recover-from=<snapshot>`.
4. The restore does not raise the etcd revision, so running clients can silently miss changes
   ([talos 15440](https://github.com/siderolabs/talos/issues/15440)). Restart kubelets, Cilium
   and controllers afterwards, or prepare the snapshot with `etcdutl snapshot restore
   --bump-revision --mark-compacted` as that issue describes (not tested here).

### What cannot be rolled back

- Writes made after the snapshot, if etcd is restored from it.
- Volume data written while the cluster was in a bad state; an etcd snapshot holds none of it.
- A 1.15 machine config read by a 1.14 node. It has to be replaced before the downgrade.
- Later, an ML-DSA Talos CA: no node can go below 1.15 until it is rotated back with
  `--with-pqc=false`.
- A rotated-out CA. Going back means another rotation.

## The first apply after the upgrade

Only when all seven nodes run 1.15.0, have soaked (suggest one week) and rollback is no longer
wanted. `mise run talos:diff` first. Expect `EtcdCAConfig`, `EtcdMemberConfig` (control planes),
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

**The cluster does not accept it.** Only the CA certificate was extracted from the blob in git
history; the credential was not used.

| | SHA-256 fingerprint starts |
|---|---|
| CA inside the leaked file | `84:2F:47:42` |
| Issuing Talos CA on all seven nodes | `33:85:01:D8` |

No node has any `acceptedCAs` entry, so the leaked client certificate chains to nothing they
trust. The current CA dates from April 2025, before the leak. The runbook's statement that the
certificate grants full control is wrong and should be corrected. Rotating the Talos CA is
therefore routine hygiene, not incident response.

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

Prerequisites: all nodes on 1.15.0; first apply done and `talos:diff` clean; tuppr idle and
suspended; all nodes Ready; rotation task and runbook fixed; console access; fresh etcd
snapshot; a copy of `talsecret.sops.yaml` and of the current `talosconfig` in a private
directory outside the repo. One rotation at a time, and nothing else changing.

**`rotate-ca` prints private keys**, in the dry run too (there a throwaway CA). Run it on a
person's terminal, never in an agent session or a logged pipeline. Every step below is a live
action needing David's yes.

1. **Dry run** (`--dry-run` defaults to true, `--kubernetes` also defaults to true, so name it):

   ```sh
   talosctl -n <control plane> rotate-ca --talos=true --kubernetes=false --with-pqc
   ```

2. **Execute**, writing the new `talosconfig` to the private directory:

   ```sh
   talosctl -n <control plane> rotate-ca --dry-run=false --talos=true --kubernetes=false \
     --with-pqc --output <private dir>/talosconfig
   ```

3. **Update `talsecret.sops.yaml`** from a control plane, without copying from the terminal.
   `.machine.ca.crt` and `.key` have the same encoding as `certs.os.crt` and `.key`:

   ```sh
   for f in crt key; do
     talosctl --talosconfig <private dir>/talosconfig -n <cp> -e <cp> \
       get machineconfig v1alpha1 -o jsonpath='{.spec}' |
       F="$f" yq -o=json 'select(.kind == null) | .machine.ca[strenv(F)]' |
       sops set --value-stdin talos/talsecret.sops.yaml "[\"certs\"][\"os\"][\"$f\"]"
   done
   ```

   Commit it through a PR. Until it is on the checkout you apply from, run no `talos:apply*`.
4. **Check the render:** `mise run talos:diff` shows no change on any node.
5. **Redistribute:** `mise run talos:genconfig` mints a new `talosconfig`; hand it to each
   holder. Confirm `tuppr-talosconfig` and `etcd-talos` were re-minted, then run the etcd backup
   job once. Unsuspend tuppr.
6. **Prove the old CA is rejected.** The old `talosconfig` unchanged proves nothing: it fails
   because it no longer trusts the server. Build a test file with the **new** `ca` and the
   **old** `crt` and `key`, in the private directory:

   ```sh
   talosctl --talosconfig <private dir>/old-client-new-ca -n <cp> -e <cp> version   # must fail: bad or unknown certificate
   ```

   Run it against a control plane and a worker. Then delete the old files. Do not run this
   with the leaked file.
7. **If it stops halfway.** Do not rerun blindly: a new run generates a third CA. Find the state
   of each node (issuing CA and `acceptedCAs` fingerprints, never the key). The phases are: new
   CA added as accepted, new CA made issuer with the old one accepted, old CA removed.
   - The old client certificate is trusted until the last phase. A node already issuing the new
     CA needs the new CA in the `talosconfig`'s `ca`.
   - Stopped in the first phase: remove the new entry from `acceptedCAs` with
     `talosctl patch mc`, and start over.
   - Stopped later: finish by hand, node by node, with `talosctl patch mc` on `.machine.ca` and
     `.machine.acceptedCAs`. The new key is in the machine config of any swapped node.
   - `talsecret.sops.yaml` must match whatever the nodes end on before any apply.

### Optional: etcd and Kubernetes CA

Only if David chooses them. Each is its own change, after the Talos one.

**etcd** (needs the applied `EtcdCAConfig`):

1. Dry run: `talosctl -n <cp> rotate-ca --talos=false --kubernetes=false --etcd=true`.
2. Execute with `--dry-run=false`.
3. Write `.issuingCA.cert` and `.key` of `EtcdCAConfig`, base64-encoded, to
   `certs.etcd.crt` and `.key` with `sops set --value-stdin`.
4. No client credential to hand out. Check `etcd status`, the defrag job and `talos:diff`.
5. Old CA rejected: every node lists no `acceptedCAs` for etcd, and an etcd client certificate
   saved before the rotation fails against port 2379.
6. Halfway: the release notes say it can be interrupted safely and started over.

**Kubernetes:**

1. Dry run: `talosctl -n <cp> rotate-ca --talos=false --kubernetes=true`.
2. Execute with `--dry-run=false`.
3. Write `.issuingCA` of `KubeAPIServerCAConfig` to `certs.k8s`, as above.
4. `talosctl kubeconfig` for every holder. Restart pods that cache the CA. The Pulumi stacks
   reach the API through the tailnet proxy and carry no cluster CA. OpenBao uses its own pod's
   CA bundle for this cluster; confirm ESO logins still succeed.
5. Old CA rejected: the old kubeconfig, with its CA data replaced by the new CA, gets an
   authentication error.
6. Halfway: see talos 14859 for the hang; the same patch-by-hand approach applies.

## Rotation task and runbook gaps

Checked `.config/mise/tasks/talos/rotate-ca` and `docs/runbooks/talos-ca-rotation.md` against
the 1.15.0 `talosctl` source.

Task:

- No `--with-pqc`, and no way to choose etcd or Kubernetes.
- No tuppr-idle check (`topf_tuppr_idle`).
- Writes the new `talosconfig` into `talos/` (gitignored, but in the checkout). Pass `--output`.
- Tells the operator to `talosctl config merge`; `TALOSCONFIG` here is the generated file, so
  `talos:genconfig` is the right way to replace it.
- Does not warn that the output, dry run included, contains private keys.
- Depends on `talos:validate-config`, which fails on 1.15 until the config change lands.

Runbook:

- Written for 1.13.8. Add the 1.15 key types, `--with-pqc` and `--etcd`.
- The step 6 test (old `talosconfig` must fail) passes even if the server still accepts the old
  client certificate. Use the new-CA, old-client file above.
- Correct the leaked-credential statement (see [above](#the-leaked-talosconfig-of-2026-08-17)).
- Replace "copy the key from the output" with the `sops set --value-stdin` step.
- Add the halfway-recovery steps.

## Not verified

- The upgrade, rollback, restore and rotations themselves. Nothing was run against the cluster
  beyond reads and `apply --dry-run`.
- Kernel 7.3 with our i915, Longhorn 1.13.1 and Cilium 1.20.6; spegel with containerd config
  version 4.
- A `talosctl` or `talosconfig` held outside this repo.
