# Git housekeeping on the forge

Forgejo's bare repositories are packed and pruned by **one daily task**,
`git_gc_repos`, and checked by another, `repo_health_check`. Git's own automatic
maintenance is off. Both are in `kubernetes/apps/coder/forgejo/helmrelease.yaml`.
Failures alert from `kubernetes/apps/coder/forgejo/loki-rules.yaml`.

| Task | When (local time) | Does | Per-repository timeout |
| --- | --- | --- | --- |
| `git_gc_repos` | 09:30 daily | `git gc`: repack, cruft-pack unreachable objects, prune those older than two weeks, rewrite the commit-graph | 30m |
| `repo_health_check` | 10:30 daily | `git fsck` | 30m |

Both go through every repository one at a time. Each failure writes a log line,
which the alerts match, and a System Notice (*Site Administration → System
notices*). A run's last status is under *Site Administration → Cron tasks*,
where *Run* starts one by hand.

## Why auto-maintenance is off

By default every push (`receive-pack`), fetch and merge ends with a detached
`git maintenance run --auto --quiet`. On a repository with more than ~6,700
loose objects, each one starts a full repack. Nothing serialises them. On the
mirror, `github-mirror/home-operations`, Renovate and the merges push dozens of
times an hour, so 4-6 repacks ran at once on the same Longhorn volume, and
`--quiet` threw away every error. `git.config` sets `receive.autoGC`,
`maintenance.auto` and `gc.auto` off. The cron task's plain `git gc` ignores
all three.

## 2026-12-08: what this replaced

- 2026-10-17 17:59 UTC: 32 loose objects in the mirror were left empty,
  probably by an unclean pod stop, before `core.fsync: committed` existed. None
  of them were reachable.
- From then on every cruft repack read them and died with
  `error: object file ./objects/00/f933b4… is empty` /
  `fatal: unable to add cruft objects`. The last real pack was written on
  11-22.
- By 12-07 the mirror held 160,947 loose objects (680 MiB) against 80k
  reachable ones, plus 148 MiB of `tmp_pack_*` left by repacks that were killed.
  Every Renovate hour Forgejo used 3-6 cores, Longhorn write latency spiked to
  13-16 s, and merges took 8-24 s (p50 12.5 s).
- The nightly fsck timed out (`context deadline exceeded`) instead of finding
  the empty objects. Its warning was in the log every night, but nothing alerted
  on it.

The fix, done by hand from inside the pod: move the empty objects out (to
`/data/git/quarantine-2026-12-08-empty-objects/`), `git repack -d -l --cruft
--cruft-expiration=2.weeks.ago --write-midx` (14.5 min with the backlog),
`git prune --expire=2.weeks.ago`, delete the `tmp_*` files, and
`git commit-graph write --reachable --split=replace` (the commit-graph still
listed commits the prune had removed, and `fsck` failed on them). The mirror
went from 933 MiB to 72 MiB.

## When an alert fires

Look at the line first:

```logql
{namespace="coder", container="forgejo"} |~ "Failed to health check repository|Repository garbage collection failed"
```

Then, in the pod (`kubectl exec -n coder deploy/forgejo -c forgejo -- sh`),
with `R=/data/git/gitea-repositories/<owner>/<name>.git`:

```bash
git -C "$R" count-objects -vH                         # count: loose objects; garbage: tmp_* files
git -C "$R" fsck --connectivity-only --no-dangling    # what is actually wrong
find "$R/objects" -path '*/objects/??/*' -type f -empty   # empty loose objects
```

**`context deadline exceeded`.** The task's TIMEOUT ran out. If `count` is in
the tens of thousands, gc has been failing for a while: find out why (below)
rather than raising the timeout.

**`object file … is empty` or `unable to add cruft objects`.** Check that the
empty objects are unreachable before you move them:

```bash
git -C "$R" rev-list --objects --all --reflog --indexed-objects | cut -c1-40 > /tmp/reach
find "$R/objects" -path '*/objects/??/*' -type f -empty | sed 's#.*/objects/##; s#/##' > /tmp/empty
grep -cFxf /tmp/empty /tmp/reach      # must be 0
```

If it is 0, move them out of `objects/` (keep them somewhere, don't delete
them), then *Run* `git_gc_repos` from the Cron tasks page. If any are
reachable, the repository has lost data: restore the volume from its volsync
backup or re-push from a clone that has the objects, and stop there.

**`Could not read <sha> … for commit-graph`** after a prune: rebuild the
commit-graph with `git -C "$R" commit-graph write --reachable --split=replace`.

Before you run anything heavy by hand, check that nothing else is repacking
(`ps -eo pid,etime,args | grep -E 'repack|pack-objects'`). Two full repacks on
this volume take far longer than one run after the other.
