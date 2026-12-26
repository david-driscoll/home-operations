# Move milky-way from celestia to twilight-sparkle

milky-way is one of Equestria's three control planes and a Proxmox VM (id 210). On celestia it has
8 GiB, and etcd and the apiserver stall when it runs out. This moves the VM to twilight-sparkle with
12 GiB, on memory and CPU given up by the two VMs already there.

Planned 2026-12-25. Run it in the daytime, one part at a time. All three parts were
done on 2026-12-25. Each part ends in a safe place to stop.

| VM | Host | Before | After | Host CPUs ([pinning](#cpu-pinning)) |
|---|---|---|---|---|
| spike (100) | twilight-sparkle | 16 GiB, 4 cores | 14 GiB, 3 cores | `10-11,26-27` |
| shining-armor (101) | twilight-sparkle | 48 GiB, 24 cores | 38 GiB, 21 cores; 20 when pinned | `0-9,16-25` |
| milky-way (210) | celestia → twilight-sparkle | 8 GiB, 4 cores | 12 GiB, 4 cores | `12-15,28-31` |

spike and shining-armor were made by hand and Pulumi does not manage their size, so this table is
the record of it. twilight-sparkle has 78 GiB and 32 threads; the three VMs add up to 64 GiB and 28
cores, the same as before, and 27 once shining-armor is pinned.

**What stays the same:** milky-way's name, IP (10.10.209.10), MAC, OS disk and etcd membership.

**What changes:** Longhorn's disk. The Samsung 990 EVO Plus stays in celestia. A new 500 GiB virtual
disk on twilight-sparkle's `local-lvm` replaces it, with writes capped at 100 MB/s because etcd
shares that pool.

## Before you start

- [ ] The preparation PR (this file) is merged and pulled. **The follow-up PR that points
      `stacks/home` at twilight-sparkle is not merged.** Merging it early runs `qm` on the wrong host.
- [ ] No Talos or Kubernetes version PR gets merged until Part 3 is done: tuppr would start rebooting
      nodes.
- [ ] `mise run talos:preflight-upgrade` passes, and `kubectl config current-context` is Equestria.
- [ ] `kubectl get talosupgrade,kubernetesupgrade` shows both `Completed`.
- [ ] `mise run talos:genconfig` has been run, so `talosctl` has a working `talosconfig`.

This is the **health check** the parts below refer to. Do not go on until all three are clean:

```sh
kubectl get nodes                                    # all Ready, none SchedulingDisabled
kubectl -n longhorn-system get volumes.longhorn.io -o json \
  | jq -r '.items[] | select(.status.robustness == "degraded" or .status.robustness == "faulted") | .status.kubernetesStatus | "\(.namespace)/\(.pvcName)"'   # prints nothing
talosctl -n 10.10.209.10,10.10.209.11,10.10.209.12 etcd status   # 3 rows, no errors
```

## Part 1: resize spike

spike serves the NFS shares and Minio. While it is down, media apps stall, and Postgres WAL
archiving and Thanos uploads wait. They resume by themselves.

1. Check that nobody is watching something, and that no TrueNAS scrub or replication is running.
2. On **twilight-sparkle**:

   ```sh
   qm shutdown 100 --timeout 600 && qm set 100 --memory 14336 --cores 3 && qm start 100
   ```

3. When TrueNAS is up, check that its pools are online, that a media app can open a file, and that
   Postgres is archiving again:

   ```sh
   kubectl get clusters.postgresql.cnpg.io -A
   ```

**Undo:** the same command with `--memory 16384 --cores 4`.

## Part 2: resize shining-armor

1. Run the health check. If an agent in Paseo runs these steps, check that its own pod is not on
   shining-armor, because the drain would stop it halfway. Cordon the node, delete the pod, and go on
   once it is back on another worker.
2. Drain it. Longhorn's `instance-manager` pods refuse eviction until the volumes have moved, and the
   drain retries by itself. If it hangs on anything else, look at what it names before forcing it.

   ```sh
   kubectl drain shining-armor --ignore-daemonsets --delete-emptydir-data --timeout=15m
   talosctl -n 10.10.206.10 shutdown
   ```

3. On **twilight-sparkle**, wait for `qm status 101` to say `stopped`. It can say `running` for a
   while after the node has gone. Then:

   ```sh
   qm set 101 --memory 38912 --cores 21 && qm start 101
   ```

4. Bring it back, then repeat the health check until Longhorn has finished rebuilding:

   ```sh
   kubectl wait --for=condition=Ready node/shining-armor --timeout=15m
   # Wait for the GPU plugin too: this must print 1. Proxmox warns that it cannot reset the GPU; that is harmless.
   kubectl get node shining-armor -o jsonpath='{.status.allocatable.amd\.com/gpu}{"\n"}'
   kubectl uncordon shining-armor
   ```

5. On **twilight-sparkle**, `free -g` must show at least 14 GiB `available`. milky-way needs 12.

**Undo:** the same steps with `--memory 49152 --cores 24`, as long as milky-way has not moved in.

## Part 3: move milky-way

From step 4 to step 7 etcd has two members running out of three. **If othalla or pegasus goes down
in that window, the Kubernetes API goes down with it.** Do not touch either of them.

### 1. Label every node with its physical host

Longhorn treats nodes without a zone as sharing one, so label them all in a single command. Labelling
them one by one would make it start moving replicas towards the first node labelled.

```sh
for n in hard-hat fluttershy kerfuffle othalla pegasus; do echo "$n $n"; done \
  | cat - <(printf '%s twilight-sparkle\n' shining-armor milky-way) \
  | xargs -P7 -L1 sh -c 'kubectl label node "$0" "topology.kubernetes.io/zone=$1" --overwrite'
kubectl get nodes -L topology.kubernetes.io/zone     # seven zones filled in, two the same
```

milky-way gets its future host now. It is one label for a short time, and it saves a second change.

These labels stay until a node is registered again. Putting them in the other nodes' Talos config can
wait until after the move (see [Afterwards](#afterwards)), because it restarts apiservers.

### 2. Move Longhorn's copies off milky-way

Every critical volume has one eligible node without a copy, so each copy can move there first and no
volume has to run with a copy missing.

```sh
kubectl cordon milky-way
# What is attached there now (tsidp, on 2026-12-25). Delete those pods so they start elsewhere.
kubectl -n longhorn-system get volumes.longhorn.io -o json \
  | jq -r '.items[] | select(.status.currentNodeID == "milky-way") | .status.kubernetesStatus | "\(.namespace)/\(.pvcName): \([.workloadsStatus[]?.podName] | join(", "))"'

kubectl -n longhorn-system patch nodes.longhorn.io milky-way --type merge \
  -p '{"spec":{"disks":{"990-evo":{"allowScheduling":false,"evictionRequested":true}}}}'
```

Wait until this prints `0`, then run the health check (milky-way will show `SchedulingDisabled`):

```sh
kubectl -n longhorn-system get replicas.longhorn.io -o json \
  | jq '[.items[] | select(.spec.nodeID == "milky-way")] | length'
```

About 90 GiB has to move. If a few `volsync-…-dst-cache` or `volsync-…-dst-dest` volumes will not
go, they are restore scratch space with a single copy. Stop and look at them; do not continue with a
non-zero count.

### 3. Back up etcd and stage the new config

```sh
mise run talos:backup-etcd
mise run talos:apply-node 10.10.209.10 --mode staged
```

The diff must show these four things and nothing else:

- the zone label
- the Longhorn disk selector
- its size, `1TB` to `535GB`
- the kube-apiserver memory limit, `4Gi` to `3Gi` (merged 2026-12-04, never applied)

If it removes `!10.10.255.10/32` from etcd's `advertisedSubnets`, the checkout is too old. Stop and pull. `staged` means it takes effect at the next boot, which is on the new host.

### 4. Shut it down

```sh
talosctl -n 10.10.209.10 etcd forfeit-leadership     # harmless if it is not the leader
kubectl drain milky-way --ignore-daemonsets --delete-emptydir-data --timeout=15m
talosctl -n 10.10.209.10 shutdown
```

Wait for `qm status 210` on celestia to say `stopped`.

### 5. Migrate the VM

On **celestia**. The two deletes are required: Proxmox refuses to migrate a VM with a passed-through
device or a local ISO.

```sh
qm config 210 | tee /root/210.before-move.conf
qm set 210 --delete hostpci0,ide2
qm migrate 210 twilight-sparkle --targetstorage local-lvm
scp /var/lib/vz/template/iso/talos-v1.14.4-847c39de8e6e.iso root@10.10.10.100:/var/lib/vz/template/iso/
```

The 64 GiB copy takes about four minutes at best on the 2.5 Gb link. On 2026-12-25 it took 33,
because `celestia-dockge` was at its memory limit and kept re-reading its files from the same SSD. If it fails, the VM and its
disks are still on celestia. The ISO is not needed to boot; the follow-up PR attaches it again.

### 6. Add the Longhorn disk and start it

On **twilight-sparkle**:

```sh
qm set 210 --memory 12288 \
  --scsi1 local-lvm:500,ssd=1,discard=on,iothread=1,backup=0      # no write cap yet, see step 7
qm config 210      # scsi0 64G, scsi1 500G, memory 12288, net0 bc:24:11:20:91:10, no hostpci0
qm start 210
```

### 7. Check the node before giving it work

```sh
kubectl wait --for=condition=Ready node/milky-way --timeout=15m
talosctl -n 10.10.209.10,10.10.209.11,10.10.209.12 etcd status    # 3 rows, raft index close together
talosctl -n 10.10.209.10 get volumestatus u-longhorn              # ready, about 535 GB
talosctl -n 10.10.209.10 mounts | grep /var/mnt/longhorn          # mounted, about 535 GB
```

Now add the write cap. Not earlier: the cap also slows discards, and Talos discards the whole disk
when it formats it, so with the cap on the volume stays at `waiting`.

```sh
qm set 210 --scsi1 local-lvm:vm-210-disk-2,ssd=1,discard=on,iothread=1,backup=0,mbps_wr=100   # on twilight-sparkle
```

The mount matters. If `/var/mnt/longhorn` is missing, Longhorn would write to the OS disk, next to
etcd. Do not continue without it.

### 8. Give Longhorn the new disk

This drops the old disk's entry, which now reports a missing disk, and adds the new one:

```sh
kubectl -n longhorn-system patch nodes.longhorn.io milky-way --type merge -p '{"spec":{"disks":{
  "990-evo": null,
  "virtual-500": {"path":"/var/mnt/longhorn","diskType":"filesystem","allowScheduling":true,"evictionRequested":false,"storageReserved":0,"tags":["ssd"]}}}}'
kubectl uncordon milky-way
kubectl -n longhorn-system get nodes.longhorn.io milky-way -o json \
  | jq '.status.diskStatus | map_values([.conditions[] | {(.type): .status}] | add)'   # Ready and Schedulable: True
```

Run the health check. Longhorn moves copies back over time (`replicaAutoBalance: best-effort`);
nothing has to be forced.

### 9. Merge the follow-up PR

It points Pulumi at twilight-sparkle, and raises celestia's ZFS cache to 4 GiB and `celestia-dockge`
to 6 GiB. Check that the `home` Stack succeeds afterwards.

## Afterwards

- For the first day, watch milky-way's available memory and etcd's disk latency. The cap can be changed
  while the VM runs. Take the volume name from `qm config 210`:

  ```sh
  qm set 210 --scsi1 local-lvm:vm-210-disk-2,ssd=1,discard=on,iothread=1,backup=0,mbps_wr=60
  ```

- The Talos config with the zone labels was applied to all seven nodes on 2026-12-25, along with older
  merged changes that had never been applied. A dry run should now show no differences.
- Talos's weekly trim is off for this disk (`longhornNoTrim` in `talos/topf.yaml`), because the write
  cap also slows discards and a trim could stall Longhorn's writes the way it stalled the format. The
  price is that space freed on the disk is not given back to `local-lvm`, which has room for all 500 GiB.
- Leave the 990 EVO Plus alone until 2027-01-01 or later, then decide what it is for.
- `local-lvm` on twilight-sparkle now has about 73 GiB unallocated. Do not put another large disk there.
- Losing twilight-sparkle now takes milky-way, shining-armor and spike together. etcd keeps quorum on
  othalla and pegasus, with no room for another failure.

## CPU pinning

Unpinned, milky-way's vCPUs float over all 32 threads. When shining-armor bursts to most of its 21
vCPUs, milky-way's land on cores whose other thread is busy, the all-core clock drops, and the
apiserver and etcd starve: no steal, no memory or disk pressure, just a long run queue. So each VM
gets whole physical cores of its own: milky-way 12-15, spike 10-11, shining-armor 0-9. Thread `n`
and `n+16` are the two halves of one core (`lscpu -e`), so that is 8 + 4 + 20 threads for 4 + 3 + 20
vCPUs, with nothing oversubscribed. shining-armor drops from 21 vCPUs to 20 to fit; it has to restart
for the pinning anyway.

Proxmox applies `affinity` only when it starts the QEMU process, so `qm set` on a running VM leaves
it pending (`qm pending <id>`). A reboot from inside Talos keeps the same process and does not apply
it. It takes `qm shutdown` and `qm start`, or a Talos shutdown and then `qm start`.

**Stopgap, no restart.** `cpulimit` is a cgroup quota and takes effect at once. It caps shining-armor
at 16 threads' worth of CPU time, which leaves room for milky-way until the pinning is live. Applied
at 12:05 PM ET on 2026-12-26; it comes off in step 5:

```sh
qm set 101 --cpulimit 16          # on twilight-sparkle
qm set 101 --delete cpulimit      # undo, once shining-armor is pinned and restarted
```

In this order, one VM at a time, with the health check clean before each:

1. **The PR that sets milky-way's affinity is merged** and the `home` Stack has succeeded.
   `qm pending 210` on twilight-sparkle shows `affinity` as pending.
2. **Pin the other two now, while they run.** Both stay pending until each one restarts:

   ```sh
   qm set 101 --cores 20 --affinity 0-9,16-25
   qm set 100 --affinity 10-11,26-27
   ```

3. **Restart milky-way.** Below, `MILKY_WAY`, `CP2` and `CP3` are the three control-plane addresses from the health check at the top, in that order. Stage the Talos config first, so the same boot picks up the apiserver's
   memory limit (the diff should show that and nothing else):

   ```sh
   mise run talos:apply-node "$MILKY_WAY" --mode staged
   talosctl -n "$MILKY_WAY" etcd forfeit-leadership     # harmless if it is not the leader
   kubectl drain milky-way --ignore-daemonsets --delete-emptydir-data --timeout=15m
   talosctl -n "$MILKY_WAY" shutdown
   ```

   On twilight-sparkle, wait for `qm status 210` to say `stopped`, then:

   ```sh
   qm start 210
   taskset -cp "$(cat /var/run/qemu-server/210.pid)"   # 12-15,28-31
   ```

   Then `kubectl uncordon milky-way` and the health check.
4. **The other control planes' memory limit.** One at a time; each restarts its kube-apiserver
   static pod. Run the health check between them:

   ```sh
   mise run talos:diff "$CP2"       # only the kube-apiserver memory limit
   mise run talos:apply-node "$CP2"
   ```

   Then the same for `$CP3`.
5. **Restart shining-armor** in a quiet daytime window, as in [Part 2](#part-2-resize-shining-armor)
   steps 1 to 4 but with `qm set 101 --delete cpulimit && qm start 101` in step 3. Not near the 4 AM
   backups or the 7 AM downscaler wake-up, when it is busiest. `taskset -cp` on its pid must print
   `0-9,16-25`, and `kubectl get node shining-armor -o jsonpath='{.status.capacity.cpu}'` 20.
6. **Restart spike** when nobody is watching anything, as in [Part 1](#part-1-resize-spike):
   `qm shutdown 100 --timeout 600 && qm start 100`. `taskset -cp` on its pid must print `10-11,26-27`.

**Undo:** `qm set <id> --delete affinity` (and `qm set 101 --cores 21`), then the same restart. For
milky-way, also remove `affinity` from `stacks/home/index.ts`, or the Stack sets it again. Removing
it from the code alone does nothing: the Stack's `qm set` only sets what it names.

## Going back to celestia

Never start a restored or older copy of milky-way's OS disk. Its etcd data would be behind the other
members. Always migrate the current one.

1. If the follow-up PR is merged, revert it first and wait for the `home` Stack. celestia needs 8 GiB
   free again.
2. If milky-way still runs, repeat step 2 for the disk `virtual-500`. Then revert its `longhornDisk`
   and `longhornSize` in `talos/topf.yaml` to `*samsung990` and nothing, stage that as in step 3, and
   shut it down as in step 4. If it does not boot at all, skip to the next step, and apply the reverted
   config once it is back on celestia.
3. On twilight-sparkle, detach the new disk and migrate:

   ```sh
   qm set 210 --delete scsi1        # keeps the data, as an "unused" disk
   qm config 210 | grep unused      # then remove that entry: qm set 210 --delete unused0
   qm migrate 210 celestia --targetstorage local-lvm
   ```

   Deleting the `unused0` entry destroys that disk. Its data also exists on other nodes only if step 2
   finished, or if every volume in the health check still has a healthy copy.
4. On celestia, `qm set 210 --memory 8192 --hostpci0 0000:05:00.0,pcie=1`, then `qm start 210`.
5. Give Longhorn the old disk back as in step 8, with the names swapped.
6. Set the zone label to `celestia`, in `topf.yaml` and on the node.
