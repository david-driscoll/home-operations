/**
 * The TrueNAS copy of the geo Garage (docs/plans/host-owned-backups.md §C3):
 * which buckets spike pulls, with which read-only key, and the shape of its
 * Cloud Sync and snapshot tasks.
 *
 * WHY. Garage replicates every write to its other nodes, and with it every
 * deletion and every bad prune: it is redundancy, not history. While skystar
 * is offline its two live nodes also share a site. spike sits on neither,
 * pulls each bucket on a schedule, and keeps ZFS snapshots of the result.
 * No Garage credential can touch those snapshots, and the pulling key can only
 * read, so a compromised TrueNAS cannot damage the source either.
 *
 * Two stacks read this list, and it is the only place it is written down:
 *
 *   stacks/system   mints `truenas-copy` with read on its buckets, then hands
 *                   both keys to spike and creates its datasets and tasks, in
 *                   the same run (garage.ts → components/truenas.ts
 *                   configureGarageCopy)
 *   stacks/backups  registers one Gatus heartbeat per bucket
 *
 * Everything here is pure, so garageTruenasCopy.test.ts can check it without a
 * Pulumi runtime or a TrueNAS.
 */
import { toGatusKey } from "./helpers.ts";
import { NETBIRD_BACKUP_BUCKET } from "./netbird/backup.ts";
import type { CloudCredentialInput, CloudSyncTaskInput, CronSchedule, NfsShareInput, SnapshotTaskInput } from "./truenas/truenas-types.ts";

/**
 * The Gatus group every pull's post-script pushes to. Load-bearing on both
 * sides: the tokens are derived from it, so renaming it orphans every push.
 */
export const TRUENAS_GARAGE_COPY_GROUP = "TrueNAS Garage Copy";

/** Every pulled bucket lands in a child of this dataset, which the snapshot tasks cover recursively. */
export const GARAGE_COPY_DATASET = "stash/backup/garage";

/**
 * The read-only keys, by the OpenBao path (`secrets` mount) of their record.
 *
 *   truenas-copy         minted for this by stacks/system (garage.ts), with
 *                        read on every bucket below that names it.
 *   pulumi-state-reader  the bootstrap ceremony's key (docs/garage-offsite-s3.md).
 *                        `pulumi-state` lives outside Pulumi, so stacks/system
 *                        has no bucket id to grant `truenas-copy` on. Backrest's
 *                        pre-sync and alpha-site's mirror read with it too.
 */
export const GARAGE_COPY_KEYS = {
  "truenas-copy": "clusters/spike/apps/garage/copy",
  "pulumi-state-reader": "apps/pulumi/state-s3-reader",
} as const;

export type GarageCopyKey = keyof typeof GARAGE_COPY_KEYS;

/**
 * Every bucket TrueNAS pulls, and the key that pulls it.
 *
 * These are the buckets already in Garage with no independent copy (§C3): the
 * CNPG archive, the Pulumi state, and each Docker host's Postgres dumps until
 * `garage-sync` retires in phase 4. skystar's is pulled although skystar is
 * offline: it holds that host's last dumps, which is reason enough. Then the
 * restic buckets, each as its first writer arrives: alpha-site's in phase 2,
 * VolSync and pgdump in phase 3, the other hosts' in phase 4.
 *
 * Never add `backrest-immich`: the library already lives on TrueNAS, so a copy
 * there would sit next to the original. Removing a bucket here deletes its
 * Cloud Sync task on the next run, and leaves its dataset and snapshots.
 *
 * `restic: true` marks a bucket that holds restic repositories and nothing
 * else, so everything in it is encrypted before it leaves its writer. Only
 * those copies get a read-only NFS export (garageCopyNfsShare), which lets a
 * restore drill read them without Garage. Never mark one that is not
 * encrypted client-side: the CNPG archive, the Postgres dumps and the Pulumi
 * state would be readable by anything that can mount the share.
 */
export const GARAGE_COPY_BUCKETS: readonly { bucket: string; key: GarageCopyKey; restic?: true }[] = [
  { bucket: "cnpg-equestria", key: "truenas-copy" },
  { bucket: "postgres-celestia", key: "truenas-copy" },
  { bucket: "postgres-luna", key: "truenas-copy" },
  { bucket: "postgres-skystar", key: "truenas-copy" },
  { bucket: "pulumi-state", key: "pulumi-state-reader" },
  { bucket: "backrest-alpha-site", key: "truenas-copy", restic: true },
  // Pulled from before its first mover writes (phase 3, step 2), so the
  // pilot can confirm a new app's prefix arrives on TrueNAS.
  { bucket: "volsync-equestria", key: "truenas-copy", restic: true },
  // The k8s pg_dump CronJob's streamed dumps (phase 3, step 5). Pulled from
  // before its first night, for the same reason.
  { bucket: "backrest-pgdump", key: "truenas-copy", restic: true },
  // NetBird's 15-minute snapshots (#2884, components/netbird/backup.ts): the
  // SQLite store, config.yaml and Traefik's acme.json. One restic repository,
  // encrypted with `resticPassword` (OpenBao `apps/netbird/server`) before it
  // leaves the VM, so this copy and its export hold ciphertext only. Restoring
  // from it needs that password, which is in OpenBao and Pulumi state, never
  // on TrueNAS. Pulled daily like the rest, so the copy trails Garage by up
  // to a day; Garage itself keeps the 15-minute history.
  { bucket: NETBIRD_BACKUP_BUCKET, key: "truenas-copy", restic: true },
];

/**
 * Every Cloud Sync task this module manages is described with this prefix.
 * TruenasVm.addGarageCopy deletes a prefixed task whose bucket is no longer
 * listed, and never touches a task without the prefix.
 */
export const GARAGE_COPY_TASK_PREFIX = "garage-copy: ";

/** SigV4 region; must match s3_api.s3_region in docker/_common/garage/garage.toml. */
const GARAGE_REGION = "garage";

/**
 * When spike pulls, in TrueNAS's local time (the estate's TIMEZONE): after the
 * Backrest queue (01:00 local, done by mid-morning), the VolSync movers (17:00-20:00
 * UTC) and the Backrest copy jobs (21:00 UTC), so the Garage hosts are
 * otherwise quiet. 18:00 local is 22:00 UTC in summer and 23:00 in winter:
 * one hour after the last copy starts in summer, two in winter.
 *
 * It was 13:00 while VolSync ran at 14:00 UTC, and moved five hours with it.
 * At 13:00 it would now pull before the movers have run.
 */
export const GARAGE_COPY_PULL_SCHEDULE: CronSchedule = { minute: "00", hour: "18", dom: "*", month: "*", dow: "*" };

/** When the snapshots are taken: well after the pulls (five hours), so each one captures a finished pull. */
const GARAGE_COPY_SNAPSHOT_HOUR = "23";

/**
 * Where spike reaches Garage: celestia's own node, through the per-node route
 * (`s3.${CLUSTER_DOMAIN}` in docker/_common/garage/compose.yaml), the decision
 * behind H4. That name is a CNAME to celestia's tailnet address, so spike
 * (tag:shared-drive) connects over WireGuard under its own `garage-truenas-copy`
 * grant, which a policy test and assertGrantPath guard
 * (stacks/unifi-network/acl-manager.ts). The two peers connect directly, so
 * the packets stay on the LAN. HTTPS matters
 * here: unlike the restic buckets, cnpg-equestria and pulumi-state are not
 * encrypted client-side. The trade-off is that the pulls stop while celestia
 * is down. Going through traefik is also why every pull carries
 * GARAGE_COPY_RCLONE_ARGS.
 */
export function garageCopyEndpoint(searchDomain: string): string {
  return `https://s3.celestia.${searchDomain}`;
}

/**
 * The rclone flags every pull runs with: ask for each object as stored, never
 * gzip-encoded.
 *
 * Every Dockge traefik entrypoint runs `compress@file`
 * (docker/_common/traefik/config.yaml), so a response over 1 KiB is gzipped
 * whenever the client accepts gzip, and it arrives with the compressed length
 * as its Content-Length. rclone's S3 backend asks for gzip by default, and it
 * only unpacks a gzip body that has no Content-Length. Anything else it keeps
 * as is: it takes the compressed length for the object's size, writes the
 * gzip stream to disk, then compares that file's MD5 with the ETag. The first
 * pulls (2026-10-01) failed exactly that way, sizes equal and "corrupted on
 * transfer: md5 hashes differ": 1394 of pulumi-state's 4272 objects, and
 * backrest-alpha-site. An object rclone cannot hash-check (a multipart ETag)
 * fails nothing, and lands gzip-wrapped.
 *
 * `--s3-use-accept-encoding-gzip=false` stops rclone sending the header, and
 * `--no-gzip-encoding` stops Go's HTTP transport from adding it. With no
 * Accept-Encoding, traefik passes the bytes through untouched. A file an
 * earlier pull left gzip-wrapped is a different size from its object, so the
 * next pull replaces it.
 */
export const GARAGE_COPY_RCLONE_ARGS = "--s3-use-accept-encoding-gzip=false --no-gzip-encoding";

/** The TrueNAS cloud credential for one of the keys above. */
export function garageCopyCredential(args: { key: GarageCopyKey; endpoint: string; accessKeyId: string; secretAccessKey: string }): CloudCredentialInput {
  return {
    name: `garage-${args.key}`,
    provider: {
      type: "S3",
      access_key_id: args.accessKeyId,
      secret_access_key: args.secretAccessKey,
      endpoint: args.endpoint,
      // Set, so TrueNAS never asks Garage for the bucket location: with an
      // empty region it calls GetBucketLocation while validating each task.
      region: GARAGE_REGION,
      skip_region: false,
      signatures_v2: false,
    },
  };
}

/** The local path a bucket is pulled into. */
export function garageCopyPath(bucket: string): string {
  return `/mnt/${GARAGE_COPY_DATASET}/${bucket}`;
}

/**
 * The read-only NFS export of a restic bucket's copy, for restore drills that
 * must not need Garage (docs/plans/host-owned-backups.md §E).
 *
 * The same mapping as the VolSync share TruenasVm.addClusterBackup creates
 * (every client user maps to `apps`), but read-only: restic reads it with
 * `--no-lock`. Cloud Sync writes the copy, and nothing else may change it.
 */
export function garageCopyNfsShare(bucket: string): { path: string; config: NfsShareInput } {
  return {
    path: garageCopyPath(bucket),
    config: {
      comment: `${GARAGE_COPY_TASK_PREFIX}${bucket} (read-only, restic)`,
      ro: true,
      mapall_user: "apps",
      mapall_group: "apps",
    },
  };
}

/**
 * The Cloud Sync task that pulls one bucket.
 *
 * PULL with SYNC: the dataset mirrors the bucket, deletions included, and the
 * snapshots are what keep a deleted or damaged object recoverable. `locks/`
 * is skipped at any depth: restic and Pulumi both keep short-lived lock files
 * there, and a copy of one is noise at best.
 *
 * `pulumi-state` also skips each stack's `.pulumi/history/` and `.pulumi/backups/`
 * (GARAGE_COPY_EXTRA_EXCLUDES). Every Pulumi update writes a full checkpoint copy
 * there, pruned after 3 days by kubernetes/apps/pulumi/history-pruner, so the
 * pull was ~8 GiB a day of files that live three days, each one pinned by the
 * dataset snapshots for the length of their retention. The checkpoints that
 * matter, `.pulumi/stacks/`, are still copied; restic (backrest plan
 * `pulumi-state`) and the alpha-site mirror skip history the same way.
 *
 * The post-script is the heartbeat. TrueNAS runs it only after rclone exits 0
 * (plugins/cloud_sync.py), so a failed pull pushes nothing and Gatus pages when
 * the 25-hour window runs out. `|| true` keeps a Gatus outage from marking a
 * good pull as failed.
 */
/** Per-bucket excludes on top of `locks/**`; see garageCopyTask. */
export const GARAGE_COPY_EXTRA_EXCLUDES: Readonly<Record<string, readonly string[]>> = {
  "pulumi-state": ["*/.pulumi/history/**", "*/.pulumi/backups/**"],
};

export function garageCopyTask(args: { bucket: string; credentialsId: number; uptimeUrl: string }): CloudSyncTaskInput {
  const token = toGatusKey(TRUENAS_GARAGE_COPY_GROUP, args.bucket);
  return {
    description: `${GARAGE_COPY_TASK_PREFIX}${args.bucket}`,
    path: garageCopyPath(args.bucket),
    credentials: args.credentialsId,
    attributes: { bucket: args.bucket, folder: "" },
    schedule: GARAGE_COPY_PULL_SCHEDULE,
    direction: "PULL",
    transfer_mode: "SYNC",
    exclude: ["locks/**", ...(GARAGE_COPY_EXTRA_EXCLUDES[args.bucket] ?? [])],
    pre_script: "",
    post_script: `curl -sf -X POST -H "Authorization: Bearer ${token}" "${args.uptimeUrl}/api/v1/endpoints/${token}/external?success=true" || true`,
    args: GARAGE_COPY_RCLONE_ARGS,
    enabled: true,
  };
}

/**
 * The four snapshot tasks on GARAGE_COPY_DATASET, decided as H3 in the plan:
 * 1 daily, 4 weekly, 4 monthly and 1 yearly. Each has its own naming schema,
 * because TrueNAS applies a task's retention only to snapshots matching its
 * schema; that is what keeps the tiers apart. Retention is by age, so "keep 4
 * weekly" is a four-week lifetime on a weekly schedule.
 *
 * The yearly snapshot pins whatever was pruned in its year, so the dataset has
 * to be sized for that (§C3).
 */
export function garageCopySnapshotTasks(): SnapshotTaskInput[] {
  const at = (schedule: Partial<CronSchedule>): CronSchedule => ({ minute: "00", hour: GARAGE_COPY_SNAPSHOT_HOUR, dom: "*", month: "*", dow: "*", ...schedule });
  const tier = (name: string, schedule: CronSchedule, lifetime_value: number, lifetime_unit: SnapshotTaskInput["lifetime_unit"]): SnapshotTaskInput => ({
    dataset: GARAGE_COPY_DATASET,
    recursive: true,
    lifetime_value,
    lifetime_unit,
    naming_schema: `garage-${name}-%Y-%m-%d_%H-%M`,
    schedule,
    enabled: true,
    exclude: [],
    allow_empty: true,
  });
  return [
    tier("daily", at({}), 1, "DAY"),
    // Sunday; TrueNAS counts dow from "1" (Monday) to "7".
    tier("weekly", at({ dow: "7" }), 4, "WEEK"),
    tier("monthly", at({ dom: "1" }), 4, "MONTH"),
    tier("yearly", at({ dom: "1", month: "1" }), 1, "YEAR"),
  ];
}
