import type { GatusDefinition } from "@openapi/application-definition.js";
import * as minio from "@pulumi/minio";
import * as pulumi from "@pulumi/pulumi";
import type { AuthentikOutputs } from "components/authentik.ts";
import { BackupPlanDirector } from "components/BackupPlanDirector.ts";
import { baoKvSecret, baoProvenance } from "components/bao.ts";
import { Tailscale } from "components/constants.ts";
import { addUptimeGatus, awaitOutput } from "components/helpers.ts";
import type { CredentialDefinition, PasswordDefinition, SshKeyDefinition } from "components/store/index.ts";
import { TailscaleMonitor } from "components/tailscale.ts";
import { CategoryEnum, OnePasswordItem, TypeEnum } from "dynamic/1password/OnePasswordItem.ts";
import { DockgeLxc, getDockageProperties } from "../../components/DockgeLxc.ts";
import { GlobalResources } from "../../components/globals.ts";
import { OpenBaoOidc } from "../../components/openbao/oidc.ts";
import { getProxmoxProperties, ProxmoxHost } from "../../components/ProxmoxHost.ts";
import { createGatusDnsUptime, StandardDns } from "../../components/StandardDns.ts";
import { TalosVm } from "../../components/TalosVm.ts";
import { TruenasVm } from "../../components/TruenasVm.ts";
import { VzdumpJob } from "../../components/vzdumpJob.ts";

const globals = new GlobalResources({}, {});
const monitor = new TailscaleMonitor(globals);
const backupDirector = new BackupPlanDirector("backup-plan-director", {
  globals,
});

const outputs = globals.store.getSecretByTitle<AuthentikOutputs>("Authentik Outputs");
const sftpClientKey = globals.store.getSecretByTitle<SshKeyDefinition>("Rclone SFTP Key");
const mainProxmoxCredentials = globals.store.getSecretByTitle<CredentialDefinition & { arch: string }>("Proxmox ApiKey");
const alphaSiteProxmoxCredentials = globals.store.getSecretByTitle<CredentialDefinition & { arch: string }>("Alpha Site Proxmox ApiKey");
const dockgeCredential = globals.store.getSecretByTitle<PasswordDefinition>("Dockge Credential");
const celestiaCluster = globals.store.getCluster("Cluster: Celestia");
const alphaSiteCluster = globals.store.getCluster("Cluster: Alpha Site");
// `protect: true` + `retainOnDelete: true` guard this bucket against the
// failure mode that `deleteBeforeReplace: true` enabled twice elsewhere in
// this repo — see components/StandardDns.ts and project memory
// (standarddns-cloudflare-import-outage, standarddns-unifi-import-armed-
// deletes) for what happens when a bad replace plan can delete-then-adopt
// an `import:` resource without a human in the loop. Don't drop `protect`
// here without reading those first. See docs/cluster-consolidation/05-import-audit.md.
const _minioBucket = new minio.S3Bucket(
  `home-operations-minio-bucket`,
  {
    acl: "private",
    bucket: pulumi.interpolate`home-operations`,
  },
  {
    provider: globals.truenasMinioProvider,
    protect: true,
    retainOnDelete: true,
    import: "home-operations",
  },
);

// Versioning on the state-archive bucket: cheap protection against a bad
// `pulumi stack export`/backend write clobbering a prior good one.
// Additive-only — does not touch the import: behavior above.
const _minioBucketVersioning = new minio.S3BucketVersioning(
  `home-operations-minio-bucket-versioning`,
  {
    bucket: _minioBucket.bucket,
    versioningConfiguration: {
      status: "Enabled",
    },
  },
  {
    provider: globals.truenasMinioProvider,
    protect: true,
  },
);

clusterWideDns(globals);

const twilightSparkleHost = new ProxmoxHost("twilight-sparkle", {
  title: "Twilight Sparkle",
  globals: globals,
  authentikOutputs: outputs,
  internalIpAddress: "10.10.10.100",
  tailscaleIpAddress: "100.111.10.100",
  proxmox: mainProxmoxCredentials,
  remote: false,
  cluster: celestiaCluster,
  peerRelay: "unifi",
  tailscaleArgs: {
    advertiseExitNode: true,
    acceptRoutes: false,
  },
  tailscaleSubnetRoutes: [],
  vmIdRange: { start: 102, end: 199 },
});
const spikeVm = new TruenasVm("spike", {
  credential: globals.truenasCredential.meta.title,
  globals: globals,
  host: twilightSparkleHost,
  ipAddress: pulumi.output("10.10.10.10"),
  tailscaleIpAddress: "100.111.10.10",
});

// CloudNativePG barman-cloud WAL archives + base backups, one bucket per
// Kubernetes cluster. These are the PITR archive: postgres cannot recycle a WAL
// segment until barman has put it here, so if a bucket is missing the cluster's
// pg_wal grows without bound (vault#119 — the ObjectStore manifests shipped
// pointing at buckets that only ever existed on Backblaze B2, and archiving
// failed with barman GeneralErrorExit/4 wrapping a NoSuchBucket).
//
// protect + retainOnDelete: destroying one of these discards the entire
// recovery window. Never let a stack destroy take them.
const _cnpgEquestriaBackups = new minio.S3Bucket(
  `cnpg-equestria-backups`,
  {
    acl: "private",
    bucket: pulumi.interpolate`cnpg-equestria`,
  },
  {
    provider: globals.truenasMinioProvider,
    protect: true,
    retainOnDelete: true,
  },
);
// The retired SGC cluster's `cnpg-sgc` bucket left this stack on 2026-11-07:
// unprotected first, then removed from code, so `retainOnDelete` made it a
// state-only removal. The bucket and its old CNPG backups are still in Minio
// until someone deletes them by hand.

const thanosStorage = new minio.S3Bucket(
  `thanos-storage`,
  {
    acl: "private",
    bucketPrefix: "thanos",
  },
  {
    provider: globals.truenasMinioProvider,
    protect: false,
    retainOnDelete: true,
  },
);

const _thanosMinioSecret = new OnePasswordItem("thanos-minio-secret", {
  title: "Thanos S3 Storage",
  category: CategoryEnum.APICredential,
  fields: {
    username: {
      type: TypeEnum.String,
      value: globals.truenasMinioProvider.minioUser,
    },
    password: {
      type: TypeEnum.Concealed,
      value: globals.truenasMinioProvider.minioPassword,
    },
    bucket: { type: TypeEnum.String, value: thanosStorage.bucket },
    endpoint: {
      type: TypeEnum.String,
      value: globals.truenasMinioProvider.minioServer,
    },
  },
});

// The OpenBao twin of the item above.
//
// This one was missing, and it is the Phase 8 "frozen twin" bug live: TWO
// ExternalSecrets read `clusters/equestria/apps/thanos/s3` (equestria observability/thanos
// and SGC observability/prometheus-proxy), but the only producer wrote
// 1Password. What they were reading is the one-time op-to-bao copy from
// 2026-08-08, version 1, never refreshed — so the day this Minio credential
// rotates, Pulumi updates 1Password, OpenBao keeps the stale value, and Thanos
// starts failing against object storage with a credential nothing shows as
// wrong. A one-time seed is a freeze, not a source.
//
// Key names must match the 1Password item exactly: both consumers `extract`
// the whole path and rewrite every key to `minio_<key>`.
if (globals.baoDualWriteEnabled) {
  baoKvSecret(
    "thanos-minio-secret-bao",
    {
      mount: "secrets",
      path: "clusters/equestria/apps/thanos/s3",
      data: {
        username: globals.truenasMinioProvider.minioUser,
        password: globals.truenasMinioProvider.minioPassword,
        bucket: thanosStorage.bucket,
        endpoint: globals.truenasMinioProvider.minioServer,
      },
      concealedFields: ["password"],
      customMetadata: baoProvenance({ source_title: "Thanos S3 Storage" }),
    },
    { provider: globals.baoProvider },
  );
} else {
  pulumi.log.warn(
    "No OpenBao credentials (BAO_TOKEN, or BAO_ROLE_ID + BAO_SECRET_ID) — skipping the OpenBao dual-write for Thanos S3 Storage. The clusters/equestria/apps/thanos/s3 path its ExternalSecrets read stays frozen until a credentialed run.",
  );
}

const celestiaHost = new ProxmoxHost("celestia", {
  globals: globals,
  authentikOutputs: outputs,
  internalIpAddress: "10.10.10.103",
  tailscaleIpAddress: "100.111.10.103",
  proxmox: mainProxmoxCredentials,
  truenas: spikeVm,
  remote: false,
  cluster: celestiaCluster,
  peerRelay: "unifi",
  tailscaleArgs: {
    advertiseExitNode: true,
    acceptRoutes: false,
  },
  tailscaleSubnetRoutes: [Tailscale.subnets.home],
  vmIdRange: { start: 302, end: 399 },
  // 15 GiB host carrying celestia-dockge (up to 12 GiB). It was held at 1 GiB while the
  // milky-way VM ran here; moving that VM back needs this and the LXC's memory
  // lowered first (docs/runbooks/milky-way-to-twilight-sparkle.md).
  zfsArcMaxBytes: 4 * 1024 ** 3,
});

// Replacement for milky-way, an equestria control plane whose board died
// 2026-11-01. Same hostname and IP; its Talos config is the `milky-way` entry in
// talos/topf.yaml. VM id 210 sits outside vmIdRange so the provider's random ids
// can never collide with it. Moved here from celestia, which had 8 GiB to give:
// docs/runbooks/milky-way-to-twilight-sparkle.md.
const _milkyWayVm = new TalosVm(
  "milky-way",
  {
    host: twilightSparkleHost,
    vmId: 210,
    cores: 4,
    // Four whole physical cores (CPU n and n+16 are SMT siblings), kept free of
    // shining-armor, the main worker on this host: when it bursts, unpinned
    // vCPUs share cores with its busy siblings and the apiserver and etcd
    // starve. shining-armor and spike get cores of their own, by hand
    // (docs/runbooks/milky-way-to-twilight-sparkle.md). Pending until a
    // `qm shutdown` and `qm start`; a reboot from inside Talos is not enough.
    affinity: "12-15,28-31",
    // At 8 GiB the apiserver and etcd stalled whenever the page cache ran out
    // (2026-12-24). The memory came from two VMs on this host that Pulumi does
    // not size: spike (now 14 GiB) and shining-armor (now 38 GiB).
    // A change needs a VM restart: let Longhorn's rebuilds settle first.
    memoryMiB: 12 * 1024,
    diskGiB: 64,
    storage: "local-lvm",
    bridge: "vmbr0",
    macAddress: "bc:24:11:20:91:10",
    // Install media only: an image factory build of
    // talos/schematics/milky-way.yaml. Later upgrades go through tuppr.
    isoUrl: "https://factory.talos.dev/image/847c39de8e6eda418acf32739379b76b06f1f82f8fcae9fa64bd78bb3e19b3e5/v1.14.4/metal-amd64.iso",
    // Longhorn's disk, on the same pool as etcd's, hence the write cap.
    // talos/topf.yaml selects it by its size, so the two must change together.
    dataDisk: { sizeGiB: 500, storage: "local-lvm", maxWriteMBps: 100 },
    start: true,
  },
  { dependsOn: [twilightSparkleHost] },
);
const celestiaBackupMount = celestiaHost.addNfsMount(spikeVm.ipAddress, "/mnt/stash/backup/");
const celestiaDataMount = celestiaHost.addNfsMount(spikeVm.ipAddress, "/mnt/stash/data/");

const alphaSiteHost = new ProxmoxHost("alpha-site", {
  title: "Alpha Site",
  globals: globals,
  authentikOutputs: outputs,
  internalIpAddress: "10.10.10.200",
  tailscaleIpAddress: "100.111.10.200",
  proxmox: alphaSiteProxmoxCredentials,
  installTailscale: false,
  remote: false,
  cluster: alphaSiteCluster,
  shortName: "as",
  tailscaleArgs: { acceptRoutes: false },
  tailscaleSubnetRoutes: [Tailscale.subnets.home],
  vmIdRange: { start: 101, end: 199 },
});

const celestiaDockgeRuntime = new DockgeLxc("celestia-dockge", {
  globals,
  credential: dockgeCredential,
  host: celestiaHost,
  vmId: 300,
  // A ceiling, not a reservation. At 4 GiB the containers (~3 GB of their own
  // memory) had no room left for file cache and re-read their binaries from the
  // boot SSD until the host's load hit 300 (2026-12-25). celestia has 15 GiB, so
  // this and the 4 GiB ZFS ARC above cannot both fill up; the ARC gives way.
  memory: 12 * 1024,
  cores: 12,
  cluster: celestiaCluster,
  tailscaleArgs: { acceptRoutes: false },
  // App names resolve to the LAN address, as on alpha-site, so LAN-routed
  // clients and NetBird gateways reach them (#2883). Not `ipAddress`: see its doc.
  publishLanIpAddress: true,
  sftpKey: sftpClientKey,
  createDockerLxc: true,
  monitor,
});
celestiaDockgeRuntime.addHostMount("/data");
celestiaDockgeRuntime.addHostMount(`/mnt/pve/${celestiaBackupMount}`, "/spike/backup");
celestiaDockgeRuntime.addHostMount(`/mnt/pve/${celestiaDataMount}`, "/spike/data");

const alphaSiteDockgeRuntime = new DockgeLxc("alpha-site-dockge", {
  globals,
  credential: dockgeCredential,
  host: alphaSiteHost,
  vmId: 100,
  ipAddress: "10.10.10.9",
  tailscaleIpAddress: "100.111.10.9",
  cluster: alphaSiteCluster,
  tailscaleArgs: { acceptRoutes: false },
  sftpKey: sftpClientKey,
  legacyTun: true, // jiangcuo ARM64 Proxmox port stubs out mknod; dev2 passthrough is unusable
  monitor,
  // This host runs authentik itself, so it uses the server's embedded outpost
  // rather than the authentik-outpost sidecar, which is suppressed by
  // docker/alpha-site/authentik-outpost/.ignore. Step 4 of section 4 in
  // docs/cluster-consolidation/07-authentik-to-alpha-site.md.
  //
  // No embeddedOutpostName: the live server calls it exactly "authentik Embedded
  // Outpost", the default in DockgeLxc — checked against the API rather than
  // assumed, which closes open question 6 in that document.
  useEmbeddedOutpost: true,
  // The forwardAuth target moves from the sidecar's service name to the authentik
  // server container on this host. Inert today — nothing here routes through that
  // middleware — but it has to be right before this host answers for SSO.
  authentikForwardAuthHost: "authentik-server",
});

// The whole container, weekly, to spike. backrest already copies each stack's
// data every night; this adds the rest (the LXC's config, Docker, the images),
// so a dead SSD means one restore instead of a rebuild. This host runs the
// primary DNS server and authentik, both frozen for the job's short second pass:
// hence early on a Sunday.
new VzdumpJob(
  "alpha-site-dockge",
  {
    globals,
    host: alphaSiteHost,
    vmId: 100,
    storage: "alpha-site-backup",
    schedule: "sun 05:15",
    pruneBackups: { "keep-weekly": "4", "keep-monthly": "3" },
    maxAgeDays: 8,
  },
  alphaSiteDockgeRuntime,
);

// Celestia monitors twilight-sparkle + itself; alpha-site monitors only itself
const celestiaPveHosts = [twilightSparkleHost, celestiaHost];
const celestiaPveVariables = {
  PROXMOX_BLACKBOX_TARGETS: `[${celestiaPveHosts.map(h => `"https://${h.tailscaleIpAddress}:8006"`).join(", ")}]`,
  PROXMOX_PVE_TARGETS: `[${celestiaPveHosts.map(h => `"${h.tailscaleIpAddress}:8006"`).join(", ")}]`,
  DNS_CLUSTER_IS_PRIMARY: "true",
};

const alphaSitePveVariables = {
  PROXMOX_BLACKBOX_TARGETS: `["https://${alphaSiteHost.tailscaleIpAddress}:8006"]`,
  PROXMOX_PVE_TARGETS: `["${alphaSiteHost.tailscaleIpAddress}:8006"]`,
};

await awaitOutput(
  alphaSiteDockgeRuntime.deployStacks({
    dependsOn: [],
    variables: alphaSitePveVariables,
  }),
);
await awaitOutput(alphaSiteHost.addUptimeGatus());

await awaitOutput(
  celestiaDockgeRuntime.deployStacks({
    dependsOn: [],
    variables: celestiaPveVariables,
  }),
);
await awaitOutput(celestiaHost.addUptimeGatus());

await awaitOutput(twilightSparkleHost.addUptimeGatus());
// TrueNAS renews its web certificate itself (ACME on spike), and this stack's
// TrueNAS client cannot connect without it: when that renewal stopped, the
// certificate lapsed and every run failed on a bare "Connection timed out".
// The certificate check addUptimeGatus adds to https endpoints is the point.
await awaitOutput(
  addUptimeGatus(
    "truenas-spike",
    globals,
    {
      endpoints: spikeVm.hostname.apply((hostname): GatusDefinition[] => [{ name: "TrueNAS", group: "Infrastructure", url: `https://${hostname}/ui/`, method: "GET", conditions: ["[STATUS] == 200"] }]),
    },
    spikeVm,
  ),
);
// The UniFi gateway (discord) renews its own web certificate too, outside this
// repo, and both UniFi providers verify it, so a lapse fails unifi-network the
// same way. It was nine days from expiry, with no https check on it, before it
// renewed alongside TrueNAS's.
await awaitOutput(
  addUptimeGatus(
    "unifi-gateway",
    globals,
    {
      endpoints: globals.searchDomain.apply((searchDomain): GatusDefinition[] => [
        { name: "UniFi Gateway", group: "Infrastructure", url: `https://discord.${searchDomain}/`, method: "GET", conditions: ["[STATUS] == 200"] },
      ]),
    },
    globals,
  ),
);
await awaitOutput(createGatusDnsUptime(globals, { parent: alphaSiteHost }));
await awaitOutput(
  backupDirector.createPlans(
    {
      dockge: celestiaDockgeRuntime,
      localRepos: true,
      cluster: celestiaCluster,
    },
    [celestiaDockgeRuntime],
  ),
);

// alpha-site's own backrest (docs/plans/host-owned-backups.md, phase 2 step 7).
// No /data, so no localRepos: it takes no copies, and its repos
// live in Garage (stacks/backups, GARAGE_BACKED_HOSTS). It depends on the
// dockge host so its first run finds the backrest stack deployed.
await awaitOutput(
  backupDirector.createPlans(
    {
      dockge: alphaSiteDockgeRuntime,
      cluster: alphaSiteCluster,
    },
    [alphaSiteDockgeRuntime],
  ),
);

monitor.exportNodeStateToOnePassword(
  [
    {
      name: twilightSparkleHost.tailscaleName,
      externalIp: twilightSparkleHost.tailscaleIpAddress,
      internalIp: twilightSparkleHost.localIpAddress,
      mac: twilightSparkleHost.macAddress,
      nodeType: "proxmox",
    },
    {
      name: celestiaHost.tailscaleName,
      externalIp: celestiaHost.tailscaleIpAddress,
      internalIp: celestiaHost.localIpAddress,
      mac: celestiaHost.macAddress,
      nodeType: "proxmox",
    },
    {
      name: alphaSiteHost.tailscaleName,
      externalIp: alphaSiteHost.tailscaleIpAddress,
      internalIp: alphaSiteHost.localIpAddress,
      mac: alphaSiteHost.macAddress,
      nodeType: "proxmox",
    },
    {
      name: celestiaDockgeRuntime.tailscaleName,
      externalIp: celestiaDockgeRuntime.tailscaleIpAddress,
      internalIp: celestiaDockgeRuntime.localIpAddress,
      mac: celestiaDockgeRuntime.macAddress,
      nodeType: "dockge",
    },
    {
      name: alphaSiteDockgeRuntime.tailscaleName,
      externalIp: alphaSiteDockgeRuntime.tailscaleIpAddress,
      internalIp: alphaSiteDockgeRuntime.localIpAddress,
      mac: alphaSiteDockgeRuntime.macAddress,
      nodeType: "dockge",
    },
    {
      name: spikeVm.tailscaleName,
      externalIp: spikeVm.tailscaleIpAddress,
      internalIp: spikeVm.ipAddress,
      mac: spikeVm.macAddress,
      nodeType: "truenas",
    },
  ],
  { parent: alphaSiteHost },
);

export const alphaSite = {
  proxmox: getProxmoxProperties(alphaSiteHost),
  dockge: getDockageProperties(alphaSiteDockgeRuntime),
  backup: alphaSiteHost.backupVolumes!,
};
export const twilightSparkle = {
  proxmox: getProxmoxProperties(twilightSparkleHost),
};
export const celestia = {
  proxmox: getProxmoxProperties(celestiaHost),
  dockge: getDockageProperties(celestiaDockgeRuntime),
  backup: celestiaHost.backupVolumes!,
};

// OpenBao human login (Authentik OIDC): admins -> policy `admin`,
// family -> read-only `viewer`. This is barrier state, so it cannot come from
// the HelmRelease config or an env var — see components/openbao/oidc.ts.
const _openbaoOidc = new OpenBaoOidc("openbao-oidc", { globals });

// No OpenBaoClusterAuth here any more. This held `openbao-sgc-auth`, the
// per-cluster kubernetes auth mount for SGC's ESO — one mount per cluster,
// because a single `kubernetes` mount pins one API server and rejects every
// other cluster's ServiceAccount tokens.
//
// SGC was decommissioned and its nodes wiped on 2026-08-17, which took
// https://10.10.209.201:6443 with it. The resource then failed every refresh
// with `configured Kubernetes cluster is unreachable`, wedging this whole
// stack at UpdateFailed — removing it is step 2 of Phase 2 in
// docs/cluster-consolidation/22-decommission-sgc.md.
//
// equestria's equivalent is deliberately absent too: it still belongs to the
// bootstrap script and would need `pulumi import` to adopt. See
// components/openbao/clusterAuth.ts.
//
// The `kubernetes-sgc` mount and the `eso-sgc` policy/role were
// `retainOnDelete`, so Pulumi never reached them; they are deleted by hand
// with the rest of the clusters/sgc/* paths (the closing pass in
// docs/cluster-consolidation/22-decommission-sgc.md).

function clusterWideDns(globals: GlobalResources) {
  StandardDns.create(
    "spike-a",
    {
      type: "A",
      hostname: pulumi.interpolate`spike.${globals.searchDomain}`,
      ipAddress: `10.10.10.10`,
    },
    globals,
    { parent: globals },
  );

  StandardDns.create(
    "spikespike-cname",
    {
      type: "CNAME",
      hostname: pulumi.interpolate`truenas.${globals.searchDomain}`,
      record: pulumi.interpolate`spike.${globals.searchDomain}`,
    },
    globals,
    { parent: globals },
  );

  StandardDns.create(
    "discord-a",
    {
      type: "A",
      hostname: pulumi.interpolate`discord.${globals.searchDomain}`,
      ipAddress: `10.10.0.1`,
    },
    globals,
    { parent: globals },
  );

  StandardDns.create(
    "discord-cname",
    {
      type: "CNAME",
      hostname: pulumi.interpolate`unifi.${globals.searchDomain}`,
      record: pulumi.interpolate`discord.${globals.searchDomain}`,
    },
    globals,
    { parent: globals },
  );

  StandardDns.create(
    "automation-a",
    {
      type: "A",
      hostname: pulumi.interpolate`replicator.${globals.searchDomain}`,
      ipAddress: `10.10.206.203`,
    },
    globals,
    { parent: globals },
  );

  // authentik's keepalived VIP (docs/authentik-active-active/PLAN.md, phase 7).
  // The vanity SSO names stay CNAMEs and are RETARGETED at this record by
  // docker/alpha-site/authentik/compose.yaml's `x-dns` block. That is an
  // in-place value update on UniFi, Technitium and Cloudflare, whereas turning
  // those CNAMEs into A records changes `type`, which Technitium and Cloudflare
  // implement as delete-then-create -- the live-DNS-destroying shape
  // components/StandardDns.ts documents. This record must exist before the
  // retarget lands, so it ships a commit ahead of it.
  StandardDns.create(
    "authentik-vip-a",
    {
      type: "A",
      hostname: pulumi.interpolate`authentik-vip.${globals.searchDomain}`,
      ipAddress: `10.10.255.10`,
    },
    globals,
    { parent: globals },
  );
}
