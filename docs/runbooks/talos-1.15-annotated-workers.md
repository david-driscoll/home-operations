> **On hold since 2027-01-01, by David's decision. Do not run this procedure: do not annotate nodes,
> and do not merge PR 3667.** The reason is
> [talos 15431](https://github.com/siderolabs/talos/issues/15431) (open on 2027-01-01, no reply):
> "ext-iscsid becomes unresponsive and unkillable under iSCSI load", reported once on Talos 1.15.0.
> We have not reproduced it. Review when the next Talos version releases; see the
> [upgrade plan](../plans/talos-1.15-upgrade.md).
>
> **The approval below covers only Talos v1.15.0 installer images, tuppr 0.5.18 and the `talos/`
> tree at `a59cefdda`.** Before use with any other Talos version, tuppr version, schematic or
> `talos/` change, verify it again and have it reviewed again.

Approved by Neo. David runs each command himself; follow the order here and the stop conditions below and in docs/plans/talos-1.15-upgrade.md.

**Result: option B works as described, and annotating does not trigger a reinstall while the plan is Completed on v1.14.8.** This is verified with tuppr 0.5.18's own code against the real worker inputs; no step of this procedure that changes the cluster has been run on it. Neo rejected the first version (Tank's), Trinity's revision and Morpheus's revision, and approved Oracle's.

## Answers

"Harness" means a Go test in the 0.5.18 clone, driving the real functions and reconciler with its mock Talos client and fake Kubernetes client, fed the live ids, images and platform. Runs, harness results and code reading are Tank's unless another name is given.

**1. Annotations.** Both on each worker: `tuppr.home-operations.com/factory-url=factory.talos.dev/metal-installer` (no scheme; a trailing slash is trimmed) and `tuppr.home-operations.com/schematic=<64-character id>`. Code: `buildTalosUpgradeImage`, `talosupgrade/upgrade.go`. The harness built `factory.talos.dev/metal-installer/<configured id>:v1.15.0` for all four and tuppr's `image.Checker` found each; the factory manifests return 200. A TOPF render of git at v1.15.0 produces the identical strings.

**2. Negative cases** (harness, on shining-armor):

| Input | Result |
|---|---|
| none, `schematic` only, or empty `factory-url` | refuses; whole plan parks in Pending |
| `factory-url` only, empty `schematic`, or a typo in the `schematic` key | **silently keeps the running schematic** (auditd stays on) |
| short, truncated or uppercase id, or id with a tag | wrong image; registry check fails; parks |
| `https://` prefix, host without path, id inside the URL | wrong image; registry check fails; parks |
| URL ending `/installer` or `/metal-installer-secureboot` | **builds and passes the registry check** (wrong installer) |
| another worker's or a control plane's id | **builds and passes; would install that node's schematic** |

A failed pre-pull leaves the plan Pending with no Job.

**3. Annotating before the merge does nothing.**
- "Needs upgrade" compares versions only (`nodeNeedsUpgrade`, `nodes.go`).
- Node updates are ignored (`SetupWithManager`: `UpdateFunc` returns false).
- Re-evaluation comes from a TalosUpgrade change, an owned Job, a Node being created (which includes controller restart), or the hourly requeue.
- Harness with annotations set: five reconciles, a same-version spec edit, and a `reset` annotation all ended `Completed`, with 0 Jobs, 0 pulls, 0 config patches.
- While the plan is `Completed`, a worker that is *off* the target version is neither reinstalled nor refused, with or without annotations: `status.completedNodes` lists all seven (Trinity read it live) and tuppr skips those without reading their version (`findNextNodes`, `upgrade.go`; Neo ran it: 0 Jobs). After a `TalosUpgrade` spec change or a `reset` the list is cleared; such a worker is then reinstalled if annotated and refused if not (code: `handleGenerationChange`, `buildTalosUpgradeImage`). No suspend is needed to annotate.

**4. During the rollout.**
- Live `prePull: true`, parallelism 1. All seven images are resolved before any pull or drain.
- Harness: one worker missing its annotations gave 0 pulls and 0 Jobs. Adding them while parked let it proceed (retry is every minute).
- Order: tuppr's node first, then alphabetical: milky-way, fluttershy, hard-hat, kerfuffle, othalla, pegasus, shining-armor. It re-sorts if the tuppr pod moves.
- Canary pause: works as the plan says. The first node's install image is synced only after unsuspend, so the annotations must still be there (code read).

**5. After each worker.** `syncNodeInstallImage` (`jobs.go`) writes `.../<configured id>:v1.15.0` (harness), the same string git renders. **`talos:diff` will not be clean after the upgrade**: it will show the 1.15 documents the plan lists under "first apply". The proof is that it shows no `installer.image` change.

**6. Removal.** Once a worker runs its configured schematic, tuppr builds the same image with or without annotations (harness). Left in place, they pin the id: a later schematic change in git is ignored and tuppr writes the old id back. `factory-url` alone pins the running one the same way. Removed while a worker is still pending on the old schematic, the whole plan parks.

**7. Rollback.** `talosctl rollback` boots the previous install: v1.14.8 on the old schematic (code read).
- The `version=v1.14.8` pin still works, with or without annotations.
- Unpinned with annotations: tuppr would move it to `<configured id>:v1.15.0`. Without them: refuses and parks the plan.
- Reverting PR 3667 with annotations on: upgraded workers go to v1.14.8 **on the auditd-off schematic**, not the old one. Workers never upgraded stay as they are, and still need the annotations for the next attempt.

**8. The argument works.**
- Talos 1.15.0 still has it (`constants.KernelParamAuditdDisabled`; `StartAuditd` skips auditd).
- The premise "these nodes are not UKI" is wrong: hard-hat, fluttershy and kerfuffle (and milky-way) boot with UKI. shining-armor, othalla and pegasus do not. No node uses Secure Boot.
- It applies either way. With `UnattendedInstallConfig` the installer forces `GrubUseUKICmdline`, and the command line comes from the new image's UKI (`cmd/installer/.../install.go`, `bootloader/grub/install.go`).
- I read `.cmdline` out of the three v1.15.0 installer images: all contain `talos.auditd.disabled=1`.

**9. `machine.nodeAnnotations`** is viable: `talos/all/32-node-labels.yaml.tpl` already renders `data.annotations` from `topf.yaml`. It costs a PR plus a config apply to four workers, and another pair to remove them.

## The procedure (David runs it)

Run from the repo root of a checkout of `main`, in bash (zsh not tested), with mise active and `kubectl` on equestria. The `kubectl get`, `gh` and `git` commands change nothing; they fail with an error without a context, a login or the named object, and an error is never a pass.

`talosctl` needs `talos/clusterconfig/talosconfig`. If it is missing, `mise run talos:genconfig` creates it. Every run of that task also writes all seven rendered machine configs, holding every cluster secret, into `talos/clusterconfig/`. So does every `mise run talos:diff`, even when `talosconfig` is already there: it depends on `validate-config`, which depends on `genconfig` (Morpheus; read in the task files). `genconfig` refuses without `topf.yaml`, an encrypted secrets bundle, an age key and `ROOT_DOMAIN` (read in the script). Delete the renders after each `genconfig` or `talos:diff` run, whether it passed or failed, not the directory (its `.gitignore` is tracked); keep `talosconfig` until step 6. `rm` fails if there is nothing to delete.

```sh
rm talos/clusterconfig/*.yaml
```

### 0. Paste these functions

```bash
want() {
  case "$1" in
    shining-armor) echo 762ff07d4ad1086f1087a7da5a4df7cf427d2fc03601727aa772ced6dcf32f27 ;;
    hard-hat) echo 2703b57fbe8fbd33223746c623f6fae9a29f414f8850306c8bcbfea333ae5186 ;;
    fluttershy|kerfuffle) echo e0973cff13686e268e58bcab8b435004acaadd32720010e419e1caf1d7eee444 ;;
  esac
}
check_ann() {
  for n in shining-armor hard-hat fluttershy kerfuffle; do
    kubectl get node "$n" -o json | jq -r --arg n "$n" --arg id "$(want "$n")" '
      (.metadata.annotations // {} | with_entries(select(.key | startswith("tuppr.home-operations.com/")))) as $a
      | {"tuppr.home-operations.com/factory-url": "factory.talos.dev/metal-installer",
         "tuppr.home-operations.com/schematic": $id} as $w
      | if $a == $w then "\($n): OK"
        else "\($n): WRONG " + ($a | tojson) end'
  done
}
node_ip() { H=$1 yq '.nodes[]|select(.host==strenv(H))|.ip' talos/topf.yaml 2>/dev/null; }
is_ip() { [[ $1 =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]; }
running_id() {
  local json id
  json=$(talosctl -n "$1" -e "$1" get extensions -o json) || { echo UNKNOWN; return; }
  id=$(jq -r 'select(.spec.metadata.name=="schematic")|.spec.metadata.version' <<<"$json")
  [[ $id =~ ^[0-9a-f]{64}$ ]] && echo "$id" || echo UNKNOWN
}
proof() {
  local n ip run out cmd svc w
  for n in shining-armor hard-hat fluttershy kerfuffle; do
    ip=$(node_ip "$n")
    is_ip "$ip" || { echo "$n UNKNOWN: no IP in talos/topf.yaml (wrong directory?)"; continue; }
    run=$(running_id "$ip")
    w=UNKNOWN
    if [ "$run" != UNKNOWN ]; then w=no; [ "$run" = "$(want "$n")" ] && w=yes; fi
    if out=$(talosctl -n "$ip" -e "$ip" read /proc/cmdline) && [ -n "$out" ]; then
      cmd=no; grep -qw 'talos.auditd.disabled=1' <<<"$out" && cmd=yes
    else cmd=UNKNOWN; fi
    out=$(talosctl -n "$ip" -e "$ip" service auditd 2>&1)
    if grep -q 'is not registered' <<<"$out"; then svc=no
    elif grep -Eq '^STATE +Running' <<<"$out"; then svc=yes
    else svc=UNKNOWN; fi
    echo "$n running=${run:0:8} is_configured=$w auditd_disabled_arg=$cmd auditd_running=$svc"
  done
}
applied() {
  local n ip run img m tag seen=
  for n in $(yq '.nodes[].host' talos/topf.yaml 2>/dev/null); do
    seen=1
    ip=$(node_ip "$n")
    is_ip "$ip" || { echo "$n UNKNOWN: no IP in talos/topf.yaml"; continue; }
    run=$(running_id "$ip")
    img=$(set -o pipefail; talosctl -n "$ip" -e "$ip" get machineconfig v1alpha1 -o jsonpath='{.spec}' | yq -r 'select(.kind=="UnattendedInstallConfig")|.installer.image' 2>/dev/null) || img=
    if [[ $img =~ ^[^[:space:]]+:v[0-9][^[:space:]]*$ ]]; then tag=${img##*:}; else img= tag=UNKNOWN; fi
    m=UNKNOWN
    if [ "$run" != UNKNOWN ] && [ -n "$img" ]; then
      m=no; [ "${img%:*}" = "factory.talos.dev/metal-installer/$run" ] && m=yes
    fi
    echo "$n applied_matches_running=$m tag=$tag"
  done
  [ -n "$seen" ] || echo "UNKNOWN: no hosts read from talos/topf.yaml (wrong directory?)"
}
```

`proof` and `applied` only read. `UNKNOWN` in any field, or on a line of its own, is neither a pass nor a `no`. It means that read failed, with one exception: `auditd_running=UNKNOWN` also appears when the read worked but auditd is in a state other than `Running` (`Starting`, `Waiting`, `Failed` or `Finished`, for example). `proof` must print four lines, `applied` seven. `proof` takes about a minute on a node that does not answer before it prints that node's line (three reads, 20 seconds each; Morpheus, against an address that never answers).

### 1. Preconditions (all read-only)

| Check | Command | Expect |
|---|---|---|
| PR not merged | `gh pr view 3667 --json state,autoMergeRequest` | `OPEN`, `null` |
| Talos tree unchanged since this was verified | `git fetch && git diff --stat a59cefdda origin/main -- talos/` | no output |
| tuppr version | `kubectl -n system-upgrade get deploy tuppr -o jsonpath='{.metadata.labels.app\.kubernetes\.io/version}{"\n"}'` | `0.5.18` |
| Talos plan | `kubectl get talosupgrade talos -o jsonpath='{.status.phase} {.status.observedGeneration}/{.metadata.generation} {.spec.talos.version} {.spec.talos.prePull}{"\n"}'` | `Completed`, equal numbers, `v1.14.8`, `true` |
| Kubernetes plan | `kubectl get kubernetesupgrade kubernetes -o jsonpath='{.status.phase}{"\n"}'` | `Completed` |
| Nodes | `kubectl get nodes -o custom-columns='NAME:.metadata.name,OS:.status.nodeInfo.osImage'` | seven on `Talos (v1.14.8)` |
| Baseline | `proof` | four of `is_configured=no auditd_disabled_arg=no auditd_running=yes` |
| No annotations yet | `check_ann` | four `WRONG {}` |
| The plan's own pre-checks | `docs/plans/talos-1.15-upgrade.md`, "Pre-checks" | pass |

About the two mise tasks in those pre-checks:
- `mise run talos:diff` depends on `validate-config`, which refuses if the `talosctl` pin or TOPF is behind `topf.yaml`, if the version pins disagree, or if a render is invalid. Exit 2 means changes. Every run leaves all seven renders on disk, also when it refuses after rendering: run `rm talos/clusterconfig/*.yaml` after it.
- `mise run talos:preflight-upgrade` fails on a node not Ready, an unreachable Talos API, or a running VolSync sync. It does not check tuppr or schematics.

**Stop** if any row differs. Every worker must show an 8-character `running=`, not `UNKNOWN`, before you annotate.

### 2. Annotate (before the plan's etcd snapshot, so the snapshot holds them)

```sh
kubectl annotate node shining-armor tuppr.home-operations.com/factory-url=factory.talos.dev/metal-installer tuppr.home-operations.com/schematic=762ff07d4ad1086f1087a7da5a4df7cf427d2fc03601727aa772ced6dcf32f27
```
```sh
kubectl annotate node hard-hat tuppr.home-operations.com/factory-url=factory.talos.dev/metal-installer tuppr.home-operations.com/schematic=2703b57fbe8fbd33223746c623f6fae9a29f414f8850306c8bcbfea333ae5186
```
```sh
kubectl annotate node fluttershy tuppr.home-operations.com/factory-url=factory.talos.dev/metal-installer tuppr.home-operations.com/schematic=e0973cff13686e268e58bcab8b435004acaadd32720010e419e1caf1d7eee444
```
```sh
kubectl annotate node kerfuffle tuppr.home-operations.com/factory-url=factory.talos.dev/metal-installer tuppr.home-operations.com/schematic=e0973cff13686e268e58bcab8b435004acaadd32720010e419e1caf1d7eee444
```

None of these four overwrites. Each refuses and changes nothing if either key already holds a different value (`error: --overwrite is false but found the following declared annotation(s): ...`, exit 1), if the node is not found, or if the API cannot be reached (Trinity, against a stub API); your RBAC can refuse too. Re-running one with the same values succeeds.

**To correct a wrong value**, run that node's line from step 5 (the removal; it succeeds even if nothing is there), then its line above again, then `check_ann`.

Then run `check_ann`. Expect four `OK` lines. A node it cannot read prints an error and no line, so three `OK` lines is a failure. **Do not merge on anything else**: this is the only guard against a wrong but valid id.

Nothing else should happen. While you annotate, before any suspend of your own, the Talos plan stays `Completed` and no Job appears (`kubectl -n system-upgrade get jobs`). If either is not so, suspend (the plan's own snapshot suspend, later, is expected and is not this):

```sh
kubectl annotate --field-manager=flux-client-side-apply talosupgrade talos tuppr.home-operations.com/suspend=stop
```

It refuses if a suspend annotation with another value is already there (stub): the plan is then already suspended, so leave it. It also refuses if tuppr's admission webhook is down (live `failurePolicy: Fail`).

### 3. Merge PR 3667, following the plan's rollout section

Merge only with all of these: four `OK` lines from `check_ann` (run it again now if time has passed since annotating); the plan back to `Completed` with no suspend annotation; no Job; the plan's pre-checks and both etcd snapshots done; and someone watching. This prints the plan's annotations; none may be `suspend`:

```sh
kubectl get talosupgrade talos -o jsonpath='{.metadata.annotations}{"\n"}'
```

Then watch:

```sh
kubectl get talosupgrade talos -o jsonpath='{.status.phase} | {.status.message}{"\n"}'
kubectl get talosupgrade talos -o jsonpath='{range .status.prePulledNodes[*]}{.nodeName} {.image}{"\n"}{end}'
kubectl get talosupgrade talos -o jsonpath='{.status.completedNodes}{"\n"}'
```

- Expect `Pending`, "Pre-pulling installer image on 7 node(s)", then `HealthChecking`, then `Draining` of the first node (`processNextBatch`; the plan has `waitForVolumeDetach: true`, so tuppr drains).
- tuppr stays in `HealthChecking` while a check fails (a VolSync sync, for example). A suspend set during that wait stops it before any drain (Neo; code: on each pass `handleSuspendAnnotation` runs before the health checks and the drain; only the alert-silence sync and `handleGenerationChange` run before it, and neither drains). If the checks pass at once there is no wait, so this is not a pause you can count on.
- Each worker's pre-pulled image must be `factory.talos.dev/metal-installer/<its id above>:v1.15.0`.
- A suspend set during pre-pull may not take effect until the first drain and Job have started.
- `Cannot build target image` or `Pre-pull failed`: that pass drains nothing. Nothing at all has been drained **only before the first node**: images are resolved again before every node, so the same message can appear with nodes already upgraded (Neo; `prepull.go`). `completedNodes` shows which. Correct the annotation (step 2); tuppr retries every 1 to 5 minutes.
- A wrong image in the list: suspend (command above), correct the annotation, then unsuspend (command under "Ways back"). The first node's upgrade may already be running. Correcting the annotation does not fix a node that already installed the wrong image: use the plan's "Rollback: one node" for it.
- The plan's other stop conditions apply.

The first node is milky-way while the tuppr pod is there. The plan suggests restarting the pod to get a worker first; that is a live action of yours.

### 4. After each worker

Run `proof`. For that worker expect `is_configured=yes auditd_disabled_arg=yes auditd_running=no`.

- The plan's canary says "same extensions as before". On a worker the `schematic` entry **changes**; the extension names stay.
- `is_configured=no` or `auditd_running=yes` on an upgraded worker: suspend and investigate.
- `UNKNOWN`: rerun. Do not count the worker as passed until every field reads. If it stays:
  - Only `auditd_running` is `UNKNOWN`: run `talosctl -n <ip> -e <ip> service auditd` (`node_ip <name>`, from section 0, prints the address for `<ip>`). A `STATE` line means the node answered and auditd is still registered, in the state shown: suspend and investigate, as for `auditd_running=yes`.
  - It prints `is not registered` (and exits 1): the node answered and auditd is off. Rerun `proof`; the worker passes once every field reads as expected.
  - That command prints any other error, or another field is `UNKNOWN`: treat the node as unreachable and use the plan's stop conditions.
- **Do not remove annotations during the rollout.**

### 5. Remove, when the plan is `Completed` and all four pass `proof`

Removal succeeds even if the keys are already gone; it fails if the node is not found or the API refuses.

```sh
kubectl annotate node shining-armor tuppr.home-operations.com/factory-url- tuppr.home-operations.com/schematic-
kubectl annotate node hard-hat tuppr.home-operations.com/factory-url- tuppr.home-operations.com/schematic-
kubectl annotate node fluttershy tuppr.home-operations.com/factory-url- tuppr.home-operations.com/schematic-
kubectl annotate node kerfuffle tuppr.home-operations.com/factory-url- tuppr.home-operations.com/schematic-
```

### 6. Final check

- `proof`: four of `yes yes no`.
- `applied`: seven of `applied_matches_running=yes tag=v1.15.0`, no `UNKNOWN`.
- `check_ann`: four `WRONG {}`.
- `mise run talos:diff` on merged `main` (needs `talosctl` 1.15.0; refuses as in step 1): only the plan's 1.15 documents, **no `installer.image` change**.
- Then `rm talos/clusterconfig/*.yaml`: that `talos:diff` wrote all seven renders again. Do this even if it failed.
- Then `rm talos/clusterconfig/talosconfig`.

### Ways back

- **Before the merge:** run the step 5 commands, and unsuspend if you suspended (command below). That is all.
- **Mid-rollout:** suspend and leave the annotations on. To resume: `kubectl annotate talosupgrade talos tuppr.home-operations.com/suspend-` (succeeds even if not suspended; refused if the webhook is down).
- **One node:** follow the plan's "Rollback: one node" and keep the annotations, including while the node is pinned. Removing them and later unpinning with a `reset` parks the whole plan.
- **Cluster (revert PR 3667):** only while no 1.15 machine config has been applied (else the plan's config rollback). In this order:
  1. Suspend (step 2 command). The webhook refuses a spec change while a node is in flight and accepts it once the plan shows suspended (`Pending`), **even though the upgrade Job is still running**.
  2. Two waits, in this order. An empty Job list right after the suspend proves nothing: tuppr creates the Job at the end of a pass that can spend many minutes pre-pulling or draining, and a suspend set during that pass does not stop it (Neo ran it; Morpheus reproduced it: no Job at the suspend, then the node cordoned and a v1.15.0 Job).
     - First wait until this prints `Pending | Controller suspended via annotation ...`: `kubectl get talosupgrade talos -o jsonpath='{.status.phase} | {.status.message}{"\n"}'`. tuppr writes that only at the start of a later pass, so the pass that could create a Job is over. If it does not appear, do not go on. If you had unsuspended only minutes before this suspend, the message can be left over from the earlier one, until the running pass writes its first status: wait ten minutes (a margin, not a tuppr setting) and read it again.
     - Then wait until `kubectl -n system-upgrade get jobs` prints `No resources found`. A finished Job is deleted after 5 minutes. Neo unsuspended a reverted plan with the Job still there: tuppr waited for v1.14.8 from a v1.15.0 node, after 30 minutes the plan was `Failed`, the node stayed cordoned on v1.15.0 and nothing else was downgraded. With the Job gone first, the revert completed normally.
  3. Merge the revert, then wait until this prints `v1.14.8`: `kubectl get talosupgrade talos -o jsonpath='{.spec.talos.version}{"\n"}'`
  4. Unsuspend (command above). **Without this no node is downgraded.**

  Upgraded workers come back as v1.14.8 with auditd still off. Keep annotations on workers never upgraded if you will retry.

  If the plan did go `Failed` that way: once no Job is left, this reset clears the failure so tuppr checks every node again (code: `handleResetAnnotation`; Neo ran it on the stranded node in his harness and it worked; not run live). It refuses like the suspend command.

  ```sh
  kubectl annotate --field-manager=flux-client-side-apply talosupgrade talos tuppr.home-operations.com/reset=revert
  ```

## Where this changes the upgrade plan

Line numbers are in `docs/plans/talos-1.15-upgrade.md`, which is unchanged.

| Plan lines | With annotated workers |
|---|---|
| 175-179 | The merge conditions also include the annotations and four `OK` from `check_ann` (step 3). |
| 220-223 | Annotate **before** this snapshot. Its `suspend=snapshot` moves the plan to `Pending`: expected, not a fault, add no second suspend. After removing it, wait for `Completed` again before merging. |
| 242-243 | Restoring this snapshot after step 5 brings the annotations back, and they pin the schematic again: remove them again. |
| 295 | Not "same list" on a worker: the `schematic` entry changes, the extension names stay. |
| 338 | `talosctl rollback` returns a worker to the old schematic, auditd on, not only the old version. |
| 340-350 | Keep the annotations while a node is pinned and when unpinning, or the `reset` parks the plan. |
| 360-361 | The revert keeps auditd off on upgraded workers. It needs the suspend, then the plan's message `Controller suspended via annotation`, then no Job left, all before the revert is merged, and the unsuspend itself after it, with or without option B. |
| 443-455 | The etcd restore is safe with annotated workers, but a worker moved back to v1.14.8 gets the auditd-off schematic. |

## Not verified

- No drain, upgrade, rollback, suspend or live annotation has been run. tuppr behaviour comes from harness runs (image building, Completed plan, merge, sync) and code reading (canary resume, webhook, watch triggers).
- `check_ann` was tested against offline stubs (Tank; Neo). The annotate, removal, correction, suspend, unsuspend and `reset` commands ran only against a local stub API (Trinity) or `--local --dry-run=client` (Tank), never the cluster, so the webhook and RBAC were not exercised. `proof` and `applied` were run live, read-only (Trinity). `talosctl` failures and `auditd_running=no` were simulated with stubs. The table's `kubectl`/`gh`/`git` one-liners were not run as written.
- The revert sequence and the `Failed` case are Neo's runs; Trinity checked the code paths, not the run. Morpheus ran the new order of waits once in the harness, with the suspend set during pre-pull: the revert then created a v1.14.8 Job. Neo has since run the leftover-message case and the `reset=revert` recovery in his harness (tuppr 0.5.18's reconciler, simulated Talos API, no pods to drain); neither was run live.
- The `talos:*` task behaviour is from reading the scripts. I did not run `talos:diff` or `preflight-upgrade` today.
- That a v1.15.0 upgrade actually boots these nodes with the argument: inferred from the installer code and image contents.
- `talosctl rollback`: what it refuses on, and which entry a UKI node picks if it holds more than two.
- That your workstation has the kube context, mise tools and age key these commands assume.

## Should David think again?

No blocker. Points to weigh:
1. A wrong but valid id, or a typo in the `schematic` key, fails silently. `check_ann` before the merge is essential. A worker already upgraded with a wrong id is not reinstalled by correcting the annotation, because it is in `completedNodes` (code).
2. Workers change two things in one reboot (1.15.0 and auditd off).
3. Reverting the PR does not give an upgraded worker its old schematic back.
4. The annotations are invisible to git; forgetting them pins the schematic.
5. Separate from option B: my earlier pre-check recorded spegel issue 1652 (1.15.0 deletes spegel 0.8.3's mirror files). I did not recheck it.
