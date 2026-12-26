import { hash } from "node:crypto";
import { readdir, readFile } from "node:fs/promises";
import { dirname, relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { FullItem } from "@1password/connect";
import * as authentikApi from "@goauthentik/api";
import type { ApplicationDefinitionSchema } from "@openapi/application-definition.js";
import type { TailscaleIp } from "@openapi/tailscale-grants.js";
import * as authentik from "@pulumi/authentik";
import { remote, type types } from "@pulumi/command";
import { all, ComponentResource, type Input, interpolate, jsonStringify, log, mergeOptions, type Output, output, type Resource, type Unwrap } from "@pulumi/pulumi";
import { RandomPassword } from "@pulumi/random";
import * as tailscale from "@pulumi/tailscale";
import { TailnetKey } from "@pulumi/tailscale";
import { baoKvSecret, baoProvenance, dockgeBaoPath, postgresBaoPath } from "components/bao.ts";
import { Tailscale } from "components/constants.ts";
import { awaitOutput, copyFileToRemote, getTailscaleSection } from "components/helpers.ts";
import { homeUlaAddress, renderHomeUlaUnit, renderIpv6Sysctl } from "components/homeLanIpv6.ts";
import type { OPClient } from "components/op.ts";
import { installTailscaleLxc, type TailscaleMonitor } from "components/tailscale.ts";
import { TECHNITIUM_LOGIN_CLUSTER, withSharedTechnitiumLogin } from "components/technitiumLogin.ts";
import { technitiumServeConfig } from "components/technitiumServe.ts";
import { OnePasswordItem, TypeEnum } from "dynamic/1password/OnePasswordItem.ts";
import { unique } from "moderndash";
import * as yaml from "yaml";
import { outpostProxyProviders } from "./authentik/proxyHostTwins.ts";
import type { AuthentikApplicationManager } from "./authentik.ts";
import { type PostgresTenantDeclaration, type PostgresTenantResources, parseDatabasesFile, parseStackPostgresDeclaration, renderPostgresEnvLocal, validatePostgresTenants } from "./dockerStackPostgres.ts";
import type { GlobalResources } from "./globals.ts";
import { getContainerHostnames } from "./helpers.ts";
import { runCommunityScriptLxc } from "./lxc.ts";
import type { ProxmoxHost } from "./ProxmoxHost.ts";
import { installPatchmonAgent } from "./patchmon.ts";
import { StandardDns } from "./StandardDns.ts";
import type { ClusterDefinition, PasswordDefinition, SshKeyDefinition } from "./store/index.ts";

const __filename = fileURLToPath(import.meta.url);
const __dirname = dirname(__filename);
const dockerPath = resolve(__dirname, "../docker");

/**
 * Tailnet service names that several hosts advertise under ONE name — Tailscale
 * VIP services, where a client resolves the name and reaches whichever
 * advertiser is up.
 *
 * `createStack` derives a service from every `Host(...)` rule pointing at the
 * tailnet domain and normally creates the `tailscale.Service` object alongside
 * the `tailscale serve` that advertises it. That is right for a per-host name
 * (`backrest-celestia`), and wrong for a shared one: the object is global to
 * the tailnet while the code runs once per site stack, so all three would own
 * it and flap it. Names listed here are created ONCE by
 * stacks/system/garage.ts; hosts only advertise them.
 *
 * Add a name here in the SAME change that adds its `Host(...)` label, or the
 * first two site stacks to run will race for the object.
 */
const SHARED_TAILSCALE_SERVICES: ReadonlySet<string> = new Set(["garage-s3", "garage-admin"]);

type ApplicationReturn = Unwrap<ReturnType<AuthentikApplicationManager["createApplication"]>>;
export type OPClientItem = Unwrap<ReturnType<OPClient["mapItem"]>>;

export interface DockgeLxcArgs {
  createDockerLxc?: boolean;
  globals: GlobalResources;
  host: ProxmoxHost;
  vmId: Input<number>;
  /**
   * The LXC's memory limit in MiB, applied with `pct set -memory` on every run.
   * It takes effect live: lowering it makes the kernel reclaim the container's
   * page cache, and only an over-limit RSS OOM-kills anything.
   *
   * Left unset, nothing manages the limit, and it stays at whatever the
   * community script created the LXC with or someone set by hand.
   */
  memory?: Input<number>;
  /**
   * The LXC's CPU core count, applied with `pct set -cores` on every run. Like
   * `memory`, it takes effect live, and left unset nothing manages it.
   */
  cores?: Input<number>;
  /**
   * A STATIC LAN address for the LXC. Besides the host A record, it is baked into
   * the community-script `vars` on hosts with `createDockerLxc`, and those vars are
   * that Command's triggers -- adding it to an existing host replaces the Command,
   * whose delete is `pct destroy --purge`. To publish an existing DHCP host's LAN
   * address, use `publishLanIpAddress` instead.
   */
  ipAddress?: TailscaleIp;
  /**
   * Publish the host A record (`dockge-<host>.<root domain>`, the CNAME target of
   * every app `Host()` name) on the LXC's LAN address (`localIpAddress`) instead of
   * its tailnet address. LAN-routed clients -- the LAN itself, tailnet subnet-route
   * users, NetBird site gateways -- can then reach the apps (#2883). DNS only:
   * `ipAddress` and everything derived from it stay as they are.
   *
   * It stays on when a host leaves the home LAN: the record follows the host to
   * its new site's LAN address, provided `lanSite` changes with the move so the
   * address is re-read. Off the home LAN that address is reachable only from that
   * site itself, or through its NetBird gateway once it has one -- not from home
   * or the bare tailnet.
   */
  publishLanIpAddress?: boolean;
  /**
   * The site whose LAN the LXC is on (e.g. "home", "ocracoke"). It is the only
   * trigger of the `<name>-ip-address` Command, so changing it re-runs
   * `hostname -I` and `localIpAddress` follows the host to its new LAN. Without it
   * the address is read once, when the LXC is first seen, and replayed from state
   * forever. Set it on any host that can move between sites, and flip it in the
   * first `up` after the host is on the new LAN (it reads whatever address the
   * LXC holds at that moment). Replacing that Command has no side effects: it has
   * no `delete`, and nothing that can destroy the LXC depends on `localIpAddress`.
   * On a non-`remote` host `ipAddress` is `localIpAddress`, so the new address
   * also reaches the compose files' `ipAddress` substitution and the host's
   * secret item.
   *
   * Left unset, the Command has no triggers, as on hosts that never move.
   */
  lanSite?: string;
  tailscaleIpAddress?: TailscaleIp;
  cluster: Input<ClusterDefinition>;
  credential: Input<PasswordDefinition>;
  tailscaleArgs?: Partial<Parameters<typeof installTailscaleLxc>[0]["args"]>;
  legacyTun?: boolean;
  sftpKey: Input<SshKeyDefinition>;
  monitor: TailscaleMonitor;
  /**
   * Docker service name that Traefik's `authentik-outpost` forwardAuth middleware
   * dials, substituted into `docker/_common/traefik/compose.yaml` as
   * `${AUTHENTIK_FORWARDAUTH_HOST}`.
   *
   * Defaults to `authentik_proxy` — the service in `docker/_common/authentik-outpost`,
   * which is what every host that runs the sidecar needs. A host running authentik
   * *locally* has no sidecar (see `useEmbeddedOutpost`) and must point this at the
   * authentik server container instead.
   *
   * This is an arg rather than a `deployStacks({ variables })` entry deliberately: the
   * variables channel has no defaulting, so a host added later that forgot the entry
   * would render a literal `${AUTHENTIK_FORWARDAUTH_HOST}` into a Traefik label and
   * fail that host's forwardAuth closed. Resolves open question 8 in
   * docs/cluster-consolidation/07-authentik-to-alpha-site.md.
   */
  authentikForwardAuthHost?: Input<string>;
  /**
   * Use the authentik server's built-in *embedded* outpost for this host's proxy
   * providers instead of standing up a per-host `Outpost` and a sidecar container.
   *
   * Only correct on a host that runs authentik itself — otherwise the embedded outpost
   * has no route to the host's services. Exactly one host in the estate qualifies
   * (alpha-site, once piece 07 lands); see that document's section 2.5 for why, and
   * for the `.ignore` that suppresses the sidecar stack alongside this flag.
   *
   * When set, `createOutpost` skips the API token mint and the `.env-token` SSH write
   * entirely — the embedded outpost needs neither, which is also what removes the
   * bootstrap loop described in section 2.4.
   */
  useEmbeddedOutpost?: boolean;
  /**
   * Name of the embedded outpost to look up when `useEmbeddedOutpost` is set.
   * authentik's built-in is conventionally "authentik Embedded Outpost", but that
   * string is a server-side default rather than anything this repo controls — hence
   * the override. Verify against the live server before relying on the default.
   */
  embeddedOutpostName?: Input<string>;
  /**
   * This host's technitium-ts sidecar advertises `svc:dns-primary`, the VIP the
   * Technitium writers use (components/technitiumServe.ts). Exactly one host at
   * a time; the rest render `{}`. Substituted into
   * `docker/_common/technitium/serve-config.tmpl` as `${TECHNITIUM_SERVE_CONFIG}`.
   *
   * An arg with a default, not a `deployStacks({ variables })` entry, for the
   * reason `authentikForwardAuthHost` gives: the variables channel has no
   * defaulting, and a host that forgot the entry would hand containerboot a
   * literal `${...}`, which it reads as bad JSON and exits on, taking the
   * Technitium container that shares its network namespace down with it.
   *
   * Meant to follow the cluster primary, but it is the VIP that moves first:
   * docs/plans/technitium-primary-alpha-site.md. Defaults to false.
   */
  servesDnsPrimary?: boolean;
}
export interface ExternalServiceOpts {
  name: Input<string>;
  hostname: Input<string>;
  backend: Input<string>;
  middleware?: string[];
  certResolver?: string;
}

export class DockgeLxc extends ComponentResource {
  public readonly tailscaleHostname: Output<string>;
  public readonly tailscaleIpAddress: Output<TailscaleIp>;
  public readonly hostname: Output<string>;
  public readonly device?: ReturnType<typeof installTailscaleLxc>;
  public readonly dns: Output<StandardDns>;
  public readonly ipAddress: Output<TailscaleIp>;
  /**
   * LAN IP of the LXC (first `hostname -I` address), regardless of remote flag.
   * Re-read only when `lanSite` changes; otherwise replayed from state.
   */
  public readonly localIpAddress: Output<TailscaleIp>;
  /** LXC vNIC MAC (net0 hwaddr, lowercase) — for DHCP reservations */
  public readonly macAddress: Output<string>;
  public readonly remoteConnection: types.input.remote.ConnectionArgs;
  public readonly credential;
  public readonly cluster: Output<ClusterDefinition>;
  private readonly ensureDynamicDir: Resource;
  public readonly shortName: string | undefined;
  public readonly tailscaleName: Output<string>;
  private readonly mountPoints: remote.Command[] = [];
  private readonly resources: Input<Resource>[];
  private readonly dockerParent: ComponentResource<any>;
  private readonly monitor: TailscaleMonitor;
  private readonly name: string;

  private readonly args: DockgeLxcArgs;

  constructor(name: string, args: DockgeLxcArgs) {
    super("home:dockge:DockgeLxc", name, {}, { parent: args.host });
    this.args = args;

    const cro = { parent: this };
    this.monitor = args.monitor;
    const cluster = output(args.cluster);
    this.dockerParent = new ComponentResource("home:dockge:DockgeLxcDockerParent", `${name}-docker`, {}, cro);
    this.cluster = cluster;
    this.shortName = args.host.shortName ?? name;
    this.name = name;

    const { hostname, tailscaleHostname, tailscaleName } = getContainerHostnames("dockge", args.host, args.globals);
    this.hostname = hostname;
    this.tailscaleHostname = tailscaleHostname;

    const tailscaleIpParts = (args.tailscaleIpAddress ?? args.host.tailscaleIpAddress).split(".");
    this.tailscaleIpAddress = output(args.tailscaleIpAddress ?? (`${tailscaleIpParts[0]}.${tailscaleIpParts[1]}.${args.host.tailscaleIpAddress[args.host.tailscaleIpAddress.length - 1]}0.100` as TailscaleIp));

    // Check if the Docker LXC container already exists on the Proxmox host
    const lxcExists = new remote.Command(
      `${name}-check-lxc-exists`,
      {
        connection: args.host.remoteConnection,
        create: interpolate`pct status ${args.vmId} 2>/dev/null && echo exists || echo missing`,
      },
      mergeOptions(cro, { dependsOn: [], ignoreChanges: ["create"] }),
    );

    const depends = [];
    if (args.createDockerLxc) {
      // Create the Docker LXC container via community-scripts.
      // mode=generated skips all whiptail menus and reads var_* directly from the environment.
      // installPromptAnswers: "n" x3 skips Portainer, Portainer Agent, and Docker TCP socket prompts
      const createDockerLxc = runCommunityScriptLxc(
        `${name}-create-docker`,
        {
          connection: args.host.remoteConnection,
          script: "https://raw.githubusercontent.com/community-scripts/ProxmoxVE/main/ct/docker.sh",
          vars: {
            ctid: args.vmId,
            hostname: name,
            unprivileged: 1,
            cpu: 4,
            ram: 8192,
            disk: 64,
            // os: "debian",
            // version: 13,
            nesting: 1,
            keyctl: 1,
            gpu: "yes",
            // Left as it is: these vars are the create Command's inputs, and a
            // change would replace (destroy and recreate) every existing LXC.
            // IPv6 is configured inside the LXC instead, the same way on old
            // and new hosts (`<name>-ipv6`, below).
            ipv6_method: "none",
            mount_fs: "nfs",
            ...(args.ipAddress ? { net: `${args.ipAddress}/16`, gateway: "10.10.0.1" } : {}),
          },
          // Skip optional docker-install.sh prompts: Portainer (n), Portainer Agent (n), TCP socket (n)
          installPromptAnswers: ["n", "n", "n"],
        },
        mergeOptions(cro, { dependsOn: [lxcExists] }),
      );
      depends.push(createDockerLxc);
    }
    const deviceInfo = installTailscaleLxc({
      connection: args.host.remoteConnection,
      parent: this,
      name: tailscaleName,
      ipAddress: this.tailscaleIpAddress,
      globals: args.globals,
      installTailscale: args.createDockerLxc ?? false,
      legacyTun: args.legacyTun,
      args: {
        advertiseTags: [...(args.tailscaleArgs?.advertiseTags ?? []), Tailscale.tag.dockge, Tailscale.tag.apps],
        acceptDns: true,
        acceptRoutes: false,
        ssh: true,
        ...args.tailscaleArgs,
      },
      vmId: args.vmId,
      dependsOn: [...depends],
    });
    depends.push(deviceInfo.apply(z => z.resource));

    // update hostname on machine
    const setHostname = new remote.Command(
      `${name}-set-hostname`,
      {
        connection: args.host.remoteConnection,
        create: interpolate`pct exec ${args.vmId} -- hostnamectl set-hostname ${name}`,
        update: interpolate`pct exec ${args.vmId} -- hostnamectl set-hostname ${name}`,
      },
      mergeOptions(cro, {
        dependsOn: [...depends],
      }),
    );

    if (args.memory !== undefined) {
      new remote.Command(
        `${name}-set-memory`,
        {
          connection: args.host.remoteConnection,
          create: interpolate`pct set ${args.vmId} -memory ${args.memory}`,
          update: interpolate`pct set ${args.vmId} -memory ${args.memory}`,
        },
        mergeOptions(cro, { dependsOn: [lxcExists, ...depends] }),
      );
    }
    if (args.cores !== undefined) {
      new remote.Command(
        `${name}-set-cores`,
        {
          connection: args.host.remoteConnection,
          create: interpolate`pct set ${args.vmId} -cores ${args.cores}`,
          update: interpolate`pct set ${args.vmId} -cores ${args.cores}`,
        },
        mergeOptions(cro, { dependsOn: [lxcExists, ...depends] }),
      );
    }

    // LAN-side identity of the LXC, read from the Proxmox host: the vNIC MAC from
    // `pct config` and the first address of `hostname -I`. Exported to 1Password so
    // consumers (e.g. UniFi DHCP reservations in stacks/unifi-network/local-dns.ts)
    // never need these hardcoded. The address is create-only, so `lanSite` is its
    // trigger: a site move replaces the Command and re-reads it (see `lanSite`).
    this.localIpAddress = new remote.Command(
      `${name}-ip-address`,
      {
        connection: args.host.remoteConnection,
        create: interpolate`pct exec ${args.vmId} -- hostname -I`,
        ...(args.lanSite === undefined ? {} : { triggers: [args.lanSite] }),
      },
      mergeOptions(cro, { dependsOn: [setHostname] }),
    ).stdout.apply(z => z.split(" ")[0].trim()) as Output<TailscaleIp>;

    this.macAddress = new remote.Command(
      `${name}-mac-address`,
      {
        connection: args.host.remoteConnection,
        create: interpolate`pct config ${args.vmId} | sed -n 's/^net0:.*hwaddr=\\([^,]*\\).*/\\1/p'`,
      },
      mergeOptions(cro, { dependsOn: [lxcExists] }),
    ).stdout.apply(z => z.trim().toLowerCase());

    this.ipAddress = args.ipAddress ? output(args.ipAddress) : args.host.remote ? this.tailscaleIpAddress : this.localIpAddress;

    this.credential = output(args.credential);
    const _connection: types.input.remote.ConnectionArgs = (this.remoteConnection = {
      host: this.tailscaleHostname,
      user: this.credential.apply(z => z.username!),
      password: this.credential.apply(z => z.password!),
    });

    this.dns = this.hostname.apply(g => {
      return StandardDns.create(
        name,
        {
          hostname: g,
          ipAddress: args.ipAddress ?? (args.publishLanIpAddress ? this.localIpAddress : this.tailscaleIpAddress),
          type: "A",
        },
        args.globals,
        cro,
      );
    });

    // Seed the copy tier's SFTP keys: rclone-sftp's server side and the copy
    // service's client side. Backrest had a client key here too, for the SFTP
    // pre-sync that pulled other hosts' stacks. Every host backs up its own
    // now (docs/plans/host-owned-backups.md), so that key went with the pull,
    // and its files are removed from /opt/stacks-data/backrest/ssh as the
    // resources go. The copy tier itself goes in phase 4.
    const sftpKeysDir = "/opt/stacks-data/rclone-sftp/keys";
    const jobsKeysDir = "/opt/stacks-data/backups/keys";

    const ensureKeysDir = new remote.Command(
      `${name}-ensure-sftp-keys-dir`,
      {
        connection: this.remoteConnection,
        create: interpolate`mkdir -p ${sftpKeysDir} ${jobsKeysDir}`,
      },
      mergeOptions(cro, { dependsOn: depends }),
    );

    this.ensureDynamicDir = new remote.Command(
      `${name}-traefik-dynamic-dir`,
      {
        connection: this.remoteConnection,
        create: "mkdir -p /opt/stacks-data/traefik/dynamic",
      },
      mergeOptions(cro, { dependsOn: depends }),
    );

    const keyWrites: any[] = [];

    const privateKeyPem = output(args.sftpKey).apply(k => `${k["private key"]?.trim()}\n`);
    const publicKeyPem = output(args.sftpKey).apply(k => `${k["public key"]?.trim()}\n`);

    // Daily trigger: changes each calendar day so Pulumi re-copies key files even if they
    // went missing on disk (Pulumi state wouldn't notice a missing file otherwise).
    const dailyTrigger = new Date().toISOString().slice(0, 10);

    keyWrites.push(
      copyFileToRemote(`${name}-sftp-authorized-keys`, {
        connection: this.remoteConnection,
        remotePath: interpolate`${sftpKeysDir}/authorized_keys`,
        content: publicKeyPem,
        parent: this.dockerParent,
        dependsOn: [ensureKeysDir],
        triggers: [dailyTrigger],
      }),
    );

    keyWrites.push(
      copyFileToRemote(`${name}-sftp-host-key`, {
        connection: this.remoteConnection,
        remotePath: interpolate`${sftpKeysDir}/host_key`,
        content: privateKeyPem,
        parent: this.dockerParent,
        dependsOn: [ensureKeysDir],
        triggers: [dailyTrigger],
      }),
    );

    // SFTP server's public key — needed by clients to verify the server identity
    keyWrites.push(
      copyFileToRemote(`${name}-sftp-host-key-pub`, {
        connection: this.remoteConnection,
        remotePath: interpolate`${sftpKeysDir}/host_key.pub`,
        content: publicKeyPem,
        parent: this.dockerParent,
        dependsOn: [ensureKeysDir],
        triggers: [dailyTrigger],
      }),
    );

    // Known-hosts entry for the SFTP server itself (used by local rclone config)
    keyWrites.push(
      copyFileToRemote(`${name}-sftp-known-hosts`, {
        connection: this.remoteConnection,
        remotePath: interpolate`${sftpKeysDir}/known_hosts`,
        content: all([this.tailscaleHostname, publicKeyPem]).apply(([h, k]) => `[${h}]:2022 ${k.trim()}\n`),
        parent: this.dockerParent,
        dependsOn: [ensureKeysDir],
        triggers: [dailyTrigger],
      }),
    );

    // Write client private key for rclone-jobs client
    keyWrites.push(
      copyFileToRemote(`${name}-jobs-client-key`, {
        connection: this.remoteConnection,
        remotePath: interpolate`${jobsKeysDir}/id_ed25519`,
        content: privateKeyPem,
        parent: this.dockerParent,
        dependsOn: [ensureKeysDir],
        triggers: [dailyTrigger],
      }),
    );
    // Write client private key for rclone-jobs client
    keyWrites.push(
      copyFileToRemote(`${name}-jobs-client-pub`, {
        connection: this.remoteConnection,
        remotePath: interpolate`${jobsKeysDir}/id_ed25519.pub`,
        content: publicKeyPem,
        parent: this.dockerParent,
        dependsOn: [ensureKeysDir],
        triggers: [dailyTrigger],
      }),
    );
    // Write server public key for known_hosts usage by clients
    keyWrites.push(
      copyFileToRemote(`${name}-jobs-server-pub`, {
        connection: this.remoteConnection,
        remotePath: interpolate`${jobsKeysDir}/server_host_key.pub`,
        content: publicKeyPem,
        parent: this.dockerParent,
        dependsOn: [ensureKeysDir],
        triggers: [dailyTrigger],
      }),
    );

    // Also generate a convenience known_hosts entry using tailscale hostname with port
    keyWrites.push(
      copyFileToRemote(`${name}-jobs-known-hosts`, {
        connection: this.remoteConnection,
        remotePath: interpolate`${jobsKeysDir}/known_hosts`,
        content: all([this.tailscaleHostname, publicKeyPem]).apply(([h, k]) => `[${h}]:2022 ${k.trim()}\n`),
        parent: this.dockerParent,
        dependsOn: [ensureKeysDir],
        triggers: [dailyTrigger],
      }),
    );

    // A stable per-host id for cAdvisor (docker/_common/prometheus mounts this
    // file). It MUST be 32 lowercase hex characters: until 2026-10-14 this wrote
    // the bare name ("celestia-dockge"), which journald rejects -- `journalctl`
    // then found no journal at all, nothing was ever vacuumed, and every boot's
    // fallback id left another orphaned /var/log/journal/<id> behind (11 GB on
    // celestia). md5 of the name keeps it stable and unique per host.
    const machineId = hash("md5", name, "hex");
    const machineIdFile = copyFileToRemote(`${name}-machine-id`, {
      connection: this.remoteConnection,
      remotePath: "/etc/machine-id",
      content: `${machineId}\n`,
      parent: this.dockerParent,
      dependsOn: [ensureKeysDir],
      triggers: [dailyTrigger],
    });
    keyWrites.push(machineIdFile);

    // PatchMon records /etc/machine-id at enrollment and only re-issues lost
    // credentials to the same id, so the stable one has to be in place first.
    // Deliberately not in `this.resources`: the stacks do not wait for it.
    installPatchmonAgent(`${name}-patchmon-agent`, { globals: args.globals, connection: this.remoteConnection, friendlyName: name }, mergeOptions(cro, { dependsOn: [machineIdFile] }));

    // Set restrictive permissions on the keys (re-applied whenever key files change)
    keyWrites.push(
      new remote.Command(
        `${name}-sftp-keys-perms`,
        {
          connection: this.remoteConnection,
          triggers: keyWrites.map(k => k.id),
          create: interpolate`chmod 700 ${sftpKeysDir} ${jobsKeysDir} && chmod 600 ${sftpKeysDir}/host_key ${sftpKeysDir}/authorized_keys ${sftpKeysDir}/known_hosts ${jobsKeysDir}/id_ed25519 ${jobsKeysDir}/id_ed25519.pub ${jobsKeysDir}/known_hosts ${jobsKeysDir}/server_host_key.pub && chown -R 65534:65534 ${sftpKeysDir} || true`,
        },
        mergeOptions(cro, { dependsOn: keyWrites }),
      ),
    );

    keyWrites.push(
      new remote.Command(
        `${name}-install-tools`,
        {
          connection: this.remoteConnection,
          create: interpolate`apt-get update && apt-get install -y jq restic rclone speedometer`,
        },
        mergeOptions(cro, { dependsOn: depends }),
      ),
    );

    this.tailscaleName = tailscaleName;

    const dockgeInfo = new OnePasswordItem(
      `${args.host.name}-dockge`,
      {
        category: FullItem.CategoryEnum.SecureNote,
        title: interpolate`DockgeLxc: ${args.host.title}`,
        tags: ["dockge", "lxc"],
        sections: {
          tailscale: getTailscaleSection(this),
          // dns: createDnsSection(this.dns),
          ssh: {
            fields: {
              hostname: {
                type: TypeEnum.String,
                value: this.tailscaleHostname,
              },
              username: {
                type: TypeEnum.String,
                value: args.globals.proxmoxCredential.username,
              },
              password: {
                type: TypeEnum.Concealed,
                value: args.globals.proxmoxCredential.password,
              },
            },
          },
        },
        fields: {
          name: { type: TypeEnum.String, value: name },
          hostname: { type: TypeEnum.String, value: this.hostname },
          ipAddress: { type: TypeEnum.String, value: this.ipAddress },
          tailscaleIpAddress: {
            type: TypeEnum.String,
            value: this.tailscaleIpAddress,
          },
        },
      },
      cro,
    );

    // Phase 8 dual-write (openbao-migration PLAN §G): the item also lands at
    // its canonical OpenBao path (`secrets/hosts/dockge/<slug>`, derived by
    // `dockgeBaoPath` in components/bao.ts) with the exact field
    // shape of the OnePasswordItem above. That prefix was seeded by the
    // one-time Phase 4 migration and then FROZE — found live the day the
    // 1Password write-back was fixed, when `DockgeLxc: Luna`'s new ipAddress
    // reached 1Password while BAO_STORE_READS consumers kept reading the
    // Phase 4 copy. 1Password stays authoritative until Phase 11 — written
    // ALONGSIDE the item, never instead of it; rollback is a plain
    // `git revert` of this block.
    if (args.globals.baoDualWriteEnabled) {
      baoKvSecret(
        `${args.host.name}-dockge-bao`,
        {
          mount: "secrets",
          path: output(args.host.title).apply(title => dockgeBaoPath(`DockgeLxc: ${title}`)),
          data: {
            name: name,
            hostname: this.hostname,
            ipAddress: this.ipAddress,
            tailscaleIpAddress: this.tailscaleIpAddress,
            ssh: {
              hostname: this.tailscaleHostname,
              username: args.globals.proxmoxCredential.username,
              password: args.globals.proxmoxCredential.password,
            },
            tailscale: {
              hostname: this.tailscaleHostname,
              ipAddress: this.tailscaleIpAddress,
            },
          },
          concealedFields: ["ssh.password"],
          customMetadata: baoProvenance({
            source_title: interpolate`DockgeLxc: ${args.host.title}`,
            source_tags: "dockge,lxc",
          }),
        },
        mergeOptions(cro, { provider: args.globals.baoProvider }),
      );
    } else {
      log.warn(
        `No OpenBao credentials (BAO_TOKEN, or BAO_ROLE_ID + BAO_SECRET_ID) — skipping the OpenBao dual-write for ${args.host.name}'s dockge item. 1Password stays authoritative; the hosts/dockge/ copy stays frozen at its Phase 4 state until a credentialed run.`,
        this,
      );
    }

    // Host-wide log caps. Docker's json-file default and journald's default
    // both grow until the disk is full, and on 2026-10-14 they had: celestia's
    // root at 100% with a 24 GB garage log, a 2.4 GB pve-exporter log and 11 GB
    // of journal.
    //
    // daemon.json is a default for containers CREATED after dockerd loads it;
    // a container keeps the log config it was created with, so existing ones
    // pick the cap up on their next recreate. log-opts are not reloadable --
    // they need a dockerd restart -- but live-restore is, so the reload below
    // turns it on and any later `systemctl restart docker` (or reboot) keeps
    // the containers running while it applies the cap.
    const dockerDaemonJson = `${JSON.stringify({ "log-driver": "json-file", "log-opts": { "max-size": "50m", "max-file": "3" }, "live-restore": true }, null, 2)}\n`;
    const dockerDaemonConfig = copyFileToRemote(`${name}-docker-daemon-json`, {
      connection: this.remoteConnection,
      remotePath: "/etc/docker/daemon.json",
      content: dockerDaemonJson,
      parent: this.dockerParent,
      dependsOn: depends,
      triggers: [dockerDaemonJson],
    });
    const dockerDaemonReload = new remote.Command(
      `${name}-docker-daemon-reload`,
      {
        connection: this.remoteConnection,
        create: "systemctl reload docker",
        triggers: [dockerDaemonConfig.id],
      },
      mergeOptions(cro, { dependsOn: [dockerDaemonConfig] }),
    );

    // journald: cap it, then drop journals that belong to any other machine id.
    // Those are the orphans the invalid /etc/machine-id above left behind; no
    // vacuum ever touches them because journald only manages its own id's dir.
    const journaldConf = "[Journal]\nSystemMaxUse=1G\n";
    const journaldConfig = copyFileToRemote(`${name}-journald-size`, {
      connection: this.remoteConnection,
      remotePath: "/etc/systemd/journald.conf.d/size.conf",
      content: journaldConf,
      parent: this.dockerParent,
      dependsOn: depends,
      triggers: [journaldConf],
    });
    const journaldApply = new remote.Command(
      `${name}-journald-apply`,
      {
        connection: this.remoteConnection,
        create: interpolate`systemctl restart systemd-journald && find /var/log/journal -mindepth 1 -maxdepth 1 -type d ! -name ${machineId} -exec rm -rf {} +`,
        triggers: [journaldConfig.id, machineId],
      },
      mergeOptions(cro, { dependsOn: [journaldConfig, ...keyWrites] }),
    );

    // IPv6 (components/homeLanIpv6.ts). SLAAC on eth0 for the site's public
    // prefix, which is what lets a host's netbird-gateway (host networking)
    // carry an exit node's IPv6. On Home, also a fixed ULA address derived from
    // the LAN IPv4 one: Technitium is advertised on it, since Google Fiber can
    // renumber the public prefix. Hosts off Home get the sysctl and a unit that
    // does nothing.
    const ipv6Sysctl = renderIpv6Sysctl();
    const ipv6SysctlFile = copyFileToRemote(`${name}-ipv6-sysctl`, {
      connection: this.remoteConnection,
      remotePath: "/etc/sysctl.d/90-ipv6-slaac.conf",
      content: ipv6Sysctl,
      parent: this.dockerParent,
      dependsOn: depends,
      triggers: [ipv6Sysctl],
    });
    const homeUlaUnit = this.localIpAddress.apply(ip => renderHomeUlaUnit(homeUlaAddress(ip)));
    const homeUlaUnitFile = copyFileToRemote(`${name}-home-ula-unit`, {
      connection: this.remoteConnection,
      remotePath: "/etc/systemd/system/home-ula.service",
      content: homeUlaUnit,
      parent: this.dockerParent,
      dependsOn: depends,
      triggers: [homeUlaUnit],
    });
    const ipv6Apply = new remote.Command(
      `${name}-ipv6`,
      {
        connection: this.remoteConnection,
        create: "sysctl -p /etc/sysctl.d/90-ipv6-slaac.conf && systemctl daemon-reload && systemctl enable home-ula.service && systemctl restart home-ula.service",
        triggers: [ipv6SysctlFile.id, homeUlaUnitFile.id],
      },
      mergeOptions(cro, { dependsOn: [ipv6SysctlFile, homeUlaUnitFile] }),
    );

    const stacksDirectory = new remote.Command(
      `${name}-stacks-directory`,
      {
        connection: this.remoteConnection,
        create: interpolate`mkdir -p /opt/stacks/ && mkdir -p /opt/stacks-data/`,
      },
      mergeOptions(cro, { dependsOn: depends }),
    );

    this.resources = [...depends, dockgeInfo, ...keyWrites, dockerDaemonReload, journaldApply, ipv6Apply, stacksDirectory];
  }

  public registerExternalService(opts: ExternalServiceOpts, dependsOn?: Resource[]) {
    return output(opts).apply(opts => {
      const content = output({
        http: {
          routers: {
            [`host-${opts.name}`]: {
              rule: `Host(\`${opts.hostname}\`)`,
              entryPoints: ["websecure"],
              service: `host-${opts.name}`,
              ...(opts.middleware?.length
                ? {
                    middlewares: opts.middleware.map(m => `- ${m}`).join("\n"),
                  }
                : {}),
              tls: {
                certResolver: opts.certResolver ?? "le",
              },
            },
            [`host-${opts.name}-tailscale`]: {
              rule: interpolate`Host(\`${opts.name}.${this.args.globals.tailscaleDomain}\`)`,
              entryPoints: ["tailscale"],
              service: `host-${opts.name}`,
              ...(opts.middleware?.length
                ? {
                    middlewares: opts.middleware.map(m => `- ${m}`).join("\n"),
                  }
                : {}),
            },
          },
          services: {
            [`host-${opts.name}`]: {
              loadBalancer: {
                servers: [{ url: opts.backend }],
              },
            },
          },
        },
      }).apply(z => yaml.stringify(z));

      const dns = StandardDns.create(
        `${opts.name}-dns-service`,
        {
          hostname: opts.hostname,
          ipAddress: this.tailscaleIpAddress,
          type: "A",
        },
        this.args.globals,
        { parent: this.dockerParent },
      );

      const tailscaleService = new tailscale.Service(
        `${opts.name}-tailscale-service-${opts.backend}`,
        {
          name: `svc:${opts.name}`,
          comment: `External service for ${opts.name} (${opts.backend})`,
          // :80 for short names (docs/plans/short-names.md E5). MagicDNS
          // answers a short name with a Service of that name (`uptime`) before
          // the root-domain search path, and a browser's plain-HTTP fallback
          // needs something there. Traefik's `tailscale` entrypoint redirects
          // every plain-HTTP request and serves none
          // (docker/_common/traefik/dynamic/short-names.yaml).
          ports: ["tcp:443", "tcp:80"],
          tags: [Tailscale.tag.dockge, Tailscale.tag.apps],
        },
        {
          parent: this,
          dependsOn: dependsOn,
          deleteBeforeReplace: true,
          provider: this.args.globals.tailscaleProvider,
          replaceOnChanges: ["*"],
        },
      );

      const tailscaleServe = new remote.Command(
        `${opts.name}-tailscale-serve-${opts.backend}`,
        {
          connection: this.remoteConnection,
          // Both ports go to the same loopback entrypoint; tailscaled sets
          // X-Forwarded-Proto: https only on the TLS one, which is how Traefik
          // tells them apart.
          create: interpolate`tailscale serve  --service=svc:${opts.name} --yes --https=443 127.0.0.1:8443 && tailscale serve  --service=svc:${opts.name} --yes --http=80 127.0.0.1:8443`,
          update: interpolate`tailscale serve  --service=svc:${opts.name} --yes --https=443 127.0.0.1:8443 && tailscale serve  --service=svc:${opts.name} --yes --http=80 127.0.0.1:8443`,
          delete: interpolate`tailscale serve clear svc:${opts.name}`,
        },
        {
          parent: this,
          dependsOn: [...(dependsOn ?? []), tailscaleService],
          deleteBeforeReplace: true,
        },
      );

      this.monitor.addService(`svc:${opts.name}`);

      const file = copyFileToRemote(`${opts.name}-route`, {
        connection: this.remoteConnection,
        remotePath: interpolate`/opt/stacks-data/traefik/dynamic/${opts.name}.yaml`,
        content: content,
        parent: this,
        triggers: [content, opts.name, opts.backend, opts.hostname, tailscaleService],
        dependsOn: output([tailscaleServe, ...this.resources, this.ensureDynamicDir, ...(dependsOn ?? [])]),
      });

      return output({ file, dns: dns, service: tailscaleService });
    });
  }

  public addHostMount(path: string, containerPath?: string) {
    const mp = new remote.Command(
      `${this.args.host.name}-dockge-${path.replace(/\//g, "-")}-mount`,
      {
        connection: this.args.host.remoteConnection,
        create: interpolate`pct set ${this.args.vmId} -mp${this.mountPoints.length} ${path},mp=${containerPath ?? path}`,
      },
      { parent: this, dependsOn: [...this.mountPoints, ...this.resources] },
    );
    this.mountPoints.push(mp);
    return mp;
  }

  public deployStacks(args: { dependsOn: Input<Resource[]>; variables?: Record<string, Input<string>> }) {
    // update hostname on machine
    const createDockerNetwork = new remote.Command(
      `${this.args.host.name}-create-docker-network`,
      {
        connection: this.args.host.remoteConnection,
        create: interpolate`pct exec ${this.args.vmId} -- docker network create dockge_default || true`,
      },
      {
        parent: this,
        dependsOn: output(args.dependsOn).apply(z => [...this.resources, ...(z ?? [])]),
      },
    );

    const dnsAuthkey = new TailnetKey(
      `${this.args.host.name}-dns-authkey`,
      {
        reusable: true,
        preauthorized: true,
        ephemeral: false,
        recreateIfInvalid: "always",
        tags: [Tailscale.tag.dns],
        description: interpolate`${this.cluster.title} Authkey for DNS service on ${this.args.host.name}`,
      },
      { parent: this, provider: this.args.globals.tailscaleProvider },
    );

    args.dependsOn = all([args.dependsOn, this.resources]).apply(([z, r]) => [...r, ...z, createDockerNetwork]);

    const replacements = [
      replaceVariable(/\$\{host\}/g, output(this.args.host.shortName ?? this.args.host.name)),
      // The dockge instance's STABLE identity — the ComponentResource name
      // ("celestia-dockge"), which is also the `name` field written to
      // `hosts/dockge/<slug>` and therefore what `getDockgeInstances()` hands
      // stacks/backups as `detail.name`. `${host}` is NOT a substitute: it is
      // `shortName ?? name`, so on alpha-site it renders "as". Anything that
      // has to line up with a cross-stack consumer of the dockge inventory
      // must use this one.
      replaceVariable(/\$\{DOCKGE_NAME\}/g, this.name),
      replaceVariable(/\$\{searchDomain\}/g, this.args.globals.searchDomain),
      replaceVariable(/\$\{ROOT_DOMAIN\}/g, this.args.globals.searchDomain),
      replaceVariable(/\$\{TIMEZONE\}/g, "America/New_York"),
      replaceVariable(/\$\{tailscaleDomain\}/g, this.args.globals.tailscaleDomain),
      replaceVariable(/\$\{hostname\}/g, this.hostname),
      replaceVariable(/\$\{tailscaleIpAddress\}/g, this.tailscaleIpAddress),
      replaceVariable(/\$\{ipAddress\}/g, this.ipAddress),
      replaceVariable(/\$\{tailscaleHostname\}/g, this.tailscaleHostname),
      replaceVariable(/\$\{TS_DNS_AUTHKEY\}/g, dnsAuthkey.key),
      replaceVariable(/\$\{CLUSTER_TITLE\}/g, this.cluster.title),
      replaceVariable(/\$\{CLUSTER_KEY\}/g, this.cluster.key),
      replaceVariable(/\$\{CLUSTER_CNAME\}/g, this.cluster.key),
      replaceVariable(
        /\$\{LOCATION\}/g,
        output(this.cluster.location).apply(loc => loc ?? "unknown"),
      ),
      replaceVariable(/\$\{CLUSTER_DOMAIN\}/g, this.cluster.rootDomain),
      // The cluster's icon URL. It used to be read as `op://Eris/Cluster: ${CLUSTER_TITLE}/icon`,
      // which was the only reference in docker/ pointing at a CLUSTER DEFINITION
      // rather than a credential — and those stopped living in a secret store in
      // Phase 8; they are checked-in YAML under /clusters. It is a public image
      // URL, so it belongs in a substitution alongside the other cluster fields,
      // not behind a secret lookup that can no longer resolve.
      replaceVariable(
        /\$\{CLUSTER_ICON\}/g,
        output(this.cluster.icon).apply(icon => icon ?? ""),
      ),
      replaceVariable(/\$\{CLUSTER_AUTHENTIK_DOMAIN\}/g, this.args.host.remote ? interpolate`authentik.${this.args.globals.tailscaleDomain}` : this.cluster.authentikDomain),
      // Defaulted, NOT sourced from args.variables — see DockgeLxcArgs. Every host
      // that runs the authentik-outpost sidecar wants the sidecar's service name;
      // only a host running authentik locally overrides it.
      replaceVariable(/\$\{AUTHENTIK_FORWARDAUTH_HOST\}/g, output(this.args.authentikForwardAuthHost ?? "authentik_proxy")),
      // Defaulted for the same reason: every host renders valid serve JSON,
      // `{}` unless this is the one advertising svc:dns-primary.
      replaceVariable(
        /\$\{TECHNITIUM_SERVE_CONFIG\}/g,
        this.args.globals.tailscaleDomain.apply(domain => technitiumServeConfig(this.args.servesDnsPrimary ?? false, domain)),
      ),
      replaceVariable(/\$\{TECHNITIUM_LOGIN_CLUSTER\}/g, TECHNITIUM_LOGIN_CLUSTER),
      replaceVariable(/\$UPTIME_API_URL/g, interpolate`https://uptime.${this.args.globals.searchDomain}`),
      ...Object.entries(args.variables ?? {}).map(([key, value]) => replaceVariable(new RegExp(`\\$\\{${key}\\}`, "g"), value)),
      // The secret-reference resolver runs last, after every ${VAR}
      // substitution above and the ${APP}/${STACK_NAME} pair prepended in
      // createStack — references are composed dynamically, so a resolver
      // running before substitution would see a syntax that matches nothing.
      // There is only one resolver now: Phase 11 converted the last 1Password
      // references, so every reference in a rendered file names OpenBao.
      (input: Input<string>, label: string) => this.args.globals.store.resolveSecretReferences(input, label),
    ];

    const stacks = all([output(readdir(resolve(dockerPath, "_common"))), output(readdir(resolve(dockerPath, this.args.host.name)))]).apply(([commonFiles, hostFiles]) =>
      unique([...hostFiles, ...commonFiles].filter(z => z !== ".keep" && !z.startsWith("."))),
    );

    // Two passes, deliberately. getStackFiles runs for EVERY stack before any
    // createStack does, because the postgres stack's generated .env-local is
    // a function of every OTHER stack's x-postgres declaration — the tenant
    // set must be complete before the first file renders. A stack suppressed
    // by .ignore returns null files here and therefore contributes no
    // declaration either, which is exactly the semantics a suppressed stack
    // should have. The per-element closures below all await this one shared
    // promise, keeping the array-of-promises shape output() unwraps cleanly
    // (an async .apply returning an Output would nest Output<Output<…>> in
    // the types and break the .filter chain downstream).
    const prepare = (stackNames: string[]) =>
      (async () => {
        const entries = await Promise.all(
          stackNames.map(async stackName => {
            const path = resolve(dockerPath, this.args.host.name, stackName);
            const files = await this.getStackFiles(stackName, resolve(dockerPath, "_common", stackName), path);
            return files ? { stackName, path, files } : null;
          }),
        );
        const active = entries.filter(z => z !== null).map(z => z!);
        return { active, postgres: await this.collectPostgresTenants(active) };
      })();

    const outpost = stacks
      .apply(stackNames => {
        const prepared = prepare(stackNames);
        return output(
          stackNames.map(async stackName => {
            const { active, postgres } = await prepared;
            const entry = active.find(e => e.stackName === stackName);
            if (!entry) {
              return null;
            }
            return this.createStack(
              entry.stackName,
              entry.files,
              entry.path,
              replacements,
              output(args.dependsOn).apply(z => [...z, ...this.mountPoints]),
              postgres,
            );
          }),
        );
      })
      .apply(z => z.filter(z => z !== null).map(z => z!))
      .apply(z => {
        z.forEach(s => log.info(`Loaded docker stack ${s.name} from ${s.path}`), this);
        return output(this.createOutpost(z.flatMap(z => z.applications)));
      });

    return outpost;
  }

  private async createOutpost(depends: ApplicationReturn[]) {
    const applicationManager = this.args.host.applicationManager;
    // Every hostname's provider, twins included (components/authentik/proxyHostTwins.ts).
    const proxyProviders = outpostProxyProviders(depends);

    if (proxyProviders.length === 0) {
      return;
    }

    // A host that runs authentik itself uses that server's embedded outpost rather
    // than a per-host Outpost fronted by a sidecar container. Two things fall away
    // with it: the sidecar (suppressed by an .ignore on the host's authentik-outpost
    // directory) and this method's live API round-trip — the embedded outpost needs
    // no token, so nothing here has to reach a running authentik to succeed. That is
    // what keeps the deploy from depending on the very server it is deploying.
    // docs/cluster-consolidation/07-authentik-to-alpha-site.md section 2.5.
    if (this.args.useEmbeddedOutpost) {
      const embeddedName = output(this.args.embeddedOutpostName ?? "authentik Embedded Outpost");
      // getOutpost returns an optional id, and a name that matches nothing comes back
      // as a successful lookup with no id rather than an error — which would otherwise
      // surface much later as an attachment against an empty outpost. Fail loudly here
      // instead, and say which knob fixes it.
      const embeddedId = all([authentik.getOutpostOutput({ name: embeddedName }, { parent: applicationManager.outpostsComponent }), embeddedName]).apply(([result, name]) => {
        if (!result.id) {
          throw new Error(`No authentik outpost named "${name}" — set embeddedOutpostName on the ` + `${this.args.host.name} DockgeLxc to whatever the live server calls its embedded outpost.`);
        }
        return result.id;
      });
      return proxyProviders.map(
        (provider, index) =>
          new authentik.OutpostProviderAttachment(
            `${this.args.host.name}-embedded-outpost-${index}`,
            {
              outpost: embeddedId,
              protocolProvider: provider.id.apply(parseFloat),
            },
            {
              parent: applicationManager.outpostsComponent,
              dependsOn: [provider],
            },
          ),
      );
    }

    const outpost = new authentik.Outpost(
      this.args.host.name,
      {
        type: "proxy",
        config: jsonStringify(
          {
            authentik_host: interpolate`https://${this.cluster.authentikDomain}/`,
            authentik_host_insecure: false,
            // container_image: "ghcr.io/goauthentik/proxy:2025.8.4",
            authentik_host_browser: interpolate`https://${this.cluster.authentikDomain}/`,
            // log_level: "trace",
            object_naming_template: `authentik-outpost`,
            docker_network: "dockge_default",
          },
          undefined,
          2,
        ),
        protocolProviders: proxyProviders.map(z => z.id.apply(parseFloat)),
      },
      {
        parent: applicationManager.outpostsComponent,
        deleteBeforeReplace: true,
        dependsOn: proxyProviders,
      },
    );

    const authentikToken = await awaitOutput(
      this.args.globals.store.getSecretByTitle<{
        credential: string;
        url: string;
      }>("Authentik Token"),
    );
    const clientConfig = new authentikApi.Configuration({
      accessToken: authentikToken.credential,
      basePath: `${authentikToken.url}/api/v3/`,
    });

    const authentikCoreApi = new authentikApi.CoreApi(clientConfig);
    const outpostId = await awaitOutput(outpost.id);
    const outpostToken = await authentikCoreApi.coreTokensViewKeyRetrieve({
      identifier: `ak-outpost-${outpostId}-api`,
    });
    const clusterKey = await awaitOutput(this.cluster.key);

    const envValues = `AUTHENTIK_TOKEN=${outpostToken.key}`;
    const environmentConfig = copyFileToRemote(`${clusterKey}-outpost-token`, {
      connection: {
        host: this.tailscaleHostname,
        user: "root",
      },
      remotePath: `/opt/stacks/authentik-outpost/.env-token`,
      content: envValues,
      parent: applicationManager.outpostsComponent,
      dependsOn: [outpost],
      triggers: [outpost.id, outpostToken.key],
    });
    return environmentConfig;
  }

  private async getStackFiles(_stackName: string, commonPath: string, path: string): Promise<Map<string, string> | null> {
    const commonFiles = await listFilesRecursive(commonPath);
    const files = await listFilesRecursive(path);

    if (commonFiles.some(z => z.endsWith(".ignore")) || files.some(z => z.endsWith(".ignore"))) {
      return null;
    }

    // The directory walk gives NO ordering guarantee — readdir yields entries in whatever
    // order the filesystem hands them back, and the old `glob` package walked directories
    // concurrently, so a deeply nested stack (prometheus, with config/, config/rules/ and
    // config/alloy/) came back in a different order from run to run. That order flows into this Map, into the
    // per-file resource list in createStack(), and finally into the compose Command's
    // positional `triggers` array — where a pure reshuffle showed up as a diff on
    // `triggers[6]`…`triggers[9]` with inputDiff:false and replaced the Command, i.e.
    // restarted a healthy Docker stack for no reason. Sort so the order is a property of
    // the file names rather than of disk timing.
    //
    // createStack() now sorts the trigger list independently as well, so this is no
    // longer the only thing standing between a concurrent directory walk and a stack
    // restart — but it is still what makes the resources get built in a sane order.
    commonFiles.sort();
    files.sort();

    const filesMap = new Map<string, string>();
    for (const file of files) {
      const relativePath = relative(path, file);
      filesMap.set(relativePath, file);
    }
    for (const file of commonFiles) {
      const relativePath = relative(commonPath, file);
      if (!filesMap.has(relativePath)) {
        filesMap.set(relativePath, file);
      }
    }

    return filesMap;
  }

  /**
   * Collect every stack's `x-postgres` declaration (plus host-level entries
   * from the postgres stack's databases.yaml) before any stack renders. The
   * postgres stack's .env-local is generated from the union — see
   * components/dockerStackPostgres.ts for the convention and lifecycle — and
   * each declaring stack gets its credential back for `${PGAPP_*}`
   * substitution into its own files.
   *
   * Reads the RAW on-disk compose.yaml, before `${…}` substitution and before
   * the vals resolver, so a declaration is literal values only and can never
   * smuggle a secret reference.
   *
   * Rotation: RandomPassword is keyed by `keepers.version`, so bumping
   * `passwordVersion` REPLACES the resource and mints a new value. It flows
   * into the generated .env-local (provision.sh's unconditional ALTER ROLE
   * applies it) and into the declaring stack's rendered files in the same
   * run; both stacks restart via their content-hash copy triggers. The app
   * may crash-loop for a cycle until postgres-provision has run — the same
   * transient as a cold host boot, converged by `restart: unless-stopped`.
   *
   * The OpenBao record (`clusters/<key>/apps/<app>/postgres`) is written for
   * humans, recovery, and cross-estate consumers. Nothing in THIS pipeline
   * reads it back — that is what makes a first deploy race-free and a
   * credential-less run non-fatal (same gate + warn shape as the dockge
   * inventory item in the constructor). It also cures the frozen-twin state
   * the alpha-site authentik path sat in: read by two .env files, written by
   * nothing.
   */
  private async collectPostgresTenants(stacks: { stackName: string; path: string; files: Map<string, string> }[]): Promise<PostgresTenantResources> {
    const postgresEntry = stacks.find(s => s.stackName === "postgres");
    const declarations: PostgresTenantDeclaration[] = [];

    for (const s of stacks) {
      const composePath = s.files.get("compose.yaml");
      if (!composePath) continue;
      const decl = parseStackPostgresDeclaration(s.stackName, await readFile(composePath, "utf-8"));
      if (decl) declarations.push(decl);
    }

    if (postgresEntry?.files.has(".env-local")) {
      // The generated file and a committed one would fight over the same
      // remotePath from two Pulumi resources. The committed era is over;
      // say so at the point of the mistake.
      throw new Error(
        `${this.args.host.name}: docker/${this.args.host.name}/postgres/.env-local is committed, but that file is GENERATED now — declare tenants via x-postgres blocks (or postgres/databases.yaml) and delete the file.`,
      );
    }
    const databasesPath = postgresEntry?.files.get("databases.yaml");
    if (databasesPath) {
      declarations.push(...parseDatabasesFile(await readFile(databasesPath, "utf-8"), `${this.args.host.name} postgres/databases.yaml`));
    }

    validatePostgresTenants(declarations, this.args.host.name);
    if (declarations.length > 0 && !postgresEntry) {
      throw new Error(`${this.args.host.name}: ${declarations.map(d => `'${d.database}'`).join(", ")} declared via x-postgres but the node has no active postgres stack (missing or .ignore'd).`);
    }

    const byStack = new Map<string, { database: string; password: Output<string> }>();
    const rendered: { database: string; ensure: "present" | "absent"; password?: Output<string> }[] = [];

    for (const decl of declarations) {
      if (decl.ensure === "absent") {
        rendered.push({ database: decl.database, ensure: "absent" });
        continue;
      }

      const password = new RandomPassword(
        `${this.shortName}-postgres-${decl.database}`,
        {
          length: 40,
          // Alphanumeric only: the value lands in an env file and in DSNs,
          // and renderPostgresEnvLocal asserts this so quoting never becomes
          // load-bearing anywhere downstream.
          special: false,
          // The rotation handle — see the method comment.
          keepers: { version: String(decl.passwordVersion) },
        },
        { parent: this.dockerParent },
      );

      if (this.args.globals.baoDualWriteEnabled) {
        baoKvSecret(
          `${this.shortName}-postgres-${decl.database}-bao`,
          {
            mount: "secrets",
            path: this.cluster.key.apply(key => postgresBaoPath(key, decl.stack ?? decl.database)),
            data: {
              username: decl.database,
              password: password.result,
              database: decl.database,
              host: "postgres",
              port: "5432",
            },
            concealedFields: ["password"],
            customMetadata: baoProvenance({
              cluster: this.cluster.key,
              stack: decl.stack ?? "databases.yaml",
              dockge_host: this.args.host.name,
            }),
          },
          { parent: this.dockerParent, provider: this.args.globals.baoProvider },
        );
      } else {
        log.warn(
          `No OpenBao credentials — skipping the OpenBao record for ${this.args.host.name}'s '${decl.database}' postgres tenant. The database still provisions (the password travels via the generated .env-local, not a bao read-back), but nothing records it for humans until a credentialed run.`,
          this,
        );
      }

      rendered.push({ database: decl.database, ensure: "present", password: password.result });
      if (decl.stack) {
        byStack.set(decl.stack, { database: decl.database, password: password.result });
      }
    }

    const envLocal = postgresEntry
      ? all(rendered.map(r => r.password ?? output(""))).apply(passwords =>
          renderPostgresEnvLocal(rendered.map((r, i) => ({ database: r.database, ensure: r.ensure, password: r.ensure === "present" ? passwords[i] : undefined }))),
        )
      : null;

    return { envLocal, byStack };
  }

  /**
   * Per-stack post-deploy hook for the postgres stack, invoked by
   * createStack's `${stackName}Init` lookup with `[composeCommand]`.
   *
   * Guarantees the provisioner re-reads the CURRENT .env-local on every
   * deploy of the stack. Without this, two Docker semantics have to line up
   * implicitly: `docker compose up -d` only recreates postgres-provision
   * when its config hash (which includes resolved env_file values) changed,
   * and the trailing `docker compose start` re-runs a stopped one-shot with
   * its CREATION-time environment — same-env today, but nothing enforces
   * that, and an out-of-band `docker compose restart` (the Dockge button)
   * never re-reads env files at all. `--force-recreate postgres-provision`
   * makes "provision runs with the environment currently on disk" an
   * explicit property of every deploy instead of a coincidence of hashing.
   *
   * It also turns provision failure into DEPLOY failure: the container is
   * `restart: "no"`, so before this its exit code was only visible in
   * `docker compose ps`. `docker wait` blocks until the container stops and
   * returns its exit code — and, crucially, returns IMMEDIATELY for a
   * container that has already exited. The first version used
   * `docker compose logs -f` as the terminator instead, and a node with zero
   * tenants lost that race: provision exits in milliseconds, `logs -f`
   * attached after the fact, and compose followed the SERVICE forever
   * waiting for a future container — skystar's first rollout hung 35+
   * minutes exactly there. The logs are printed after the wait, non-following.
   *
   * Triggered by the compose Command resource itself: any stack-file change
   * replaces that Command (its triggers are the copy-resource ids), which
   * changes this command's trigger and re-runs it. A run where nothing in
   * the stack changed re-runs neither.
   *
   * Public because the only caller is createStack's dynamic string lookup —
   * `private` reads as unreachable to static analysis (biome's unsafe fix
   * would delete the hook outright).
   */
  public postgresInit(dependsOn: Input<Resource>[]) {
    return new remote.Command(
      `${this.shortName}-postgres-provision-reconcile`,
      {
        connection: this.remoteConnection,
        create: `set -e; cd /opt/stacks/postgres; docker compose -f compose.yaml up -d --force-recreate postgres-provision; rc="$(docker wait postgres-provision)"; docker logs --tail 100 postgres-provision; echo "postgres-provision exited with code $rc"; exit "$rc"`,
        triggers: [dependsOn],
      },
      { parent: this.dockerParent, dependsOn },
    );
  }

  private createStack(
    stackName: string,
    files: Map<string, string>,
    path: string,
    replacements: ((input: Output<string>, label: string) => Output<string>)[],
    dependsOn: Input<Resource[]>,
    postgres: PostgresTenantResources,
  ): Output<{
    name: string;
    path: string;
    compose?: remote.Command;
    applications: ApplicationReturn[];
  }> {
    const copyFiles = [];
    // Trigger identities for this stack's compose Command, tracked separately
    // from `copyFiles` because the two need different guarantees. `copyFiles`
    // is a dependency set, where order is irrelevant; `triggers` is an ORDERED
    // array that the command provider treats as force-new, so a pure reorder —
    // same resources, same ids — is enough to replace the Command and restart
    // the stack's containers. Each entry therefore carries the Pulumi resource
    // name as a stable key and the array is sorted by it before use, so the
    // triggers depend only on WHICH resources exist, never on the order they
    // happened to be constructed in.
    const composeTriggers: { key: string; id: any }[] = [];
    const _cluster = this.cluster;
    const tailscaleDomain = this.args.globals.tailscaleDomain;
    // Prepend stack-specific substitutions so they run BEFORE the vaultRegex resolver.
    // vaultRegex is the last item in the inherited replacements array; if APP/STACK_NAME
    // were appended after it, op:// paths like "op://Eris/${CLUSTER_KEY}-${APP}-oidc-credentials/..."
    // would still contain "${APP}" when the resolver runs and the regex would fail to match.
    replacements = [replaceVariable(/\$\{STACK_NAME\}/g, stackName), replaceVariable(/\$\{APP\}/g, stackName), ...replacements];

    // A stack that declared an x-postgres tenant gets its credential
    // substituted straight into its own files — no OpenBao read-back, so a
    // first deploy cannot race the secret's own write, and the app, the
    // provisioner, and the OpenBao record all descend from the same
    // RandomPassword. Tokens: ${PGAPP_USER}, ${PGAPP_PASSWORD},
    // ${PGAPP_DATABASE} — user and database are the same identifier by the
    // provision.sh convention, but spelling them separately keeps consumer
    // env files honest about which is which.
    const pgTenant = postgres.byStack.get(stackName);
    if (pgTenant) {
      replacements = [replaceVariable(/\$\{PGAPP_PASSWORD\}/g, pgTenant.password), replaceVariable(/\$\{PGAPP_USER\}/g, pgTenant.database), replaceVariable(/\$\{PGAPP_DATABASE\}/g, pgTenant.database), ...replacements];
    }

    let hasCompose = false;
    let hasInit = false;

    // Pluggable per-stack post-deploy hook: a method named `${stackName}Init` on this class,
    // if present, is invoked once the stack's compose command has been created. This lets
    // individual stacks (e.g. technitium) override default behavior — such as generic DNS
    // record creation below — without special-casing them inline.
    const stackInitMethod = (this as unknown as Record<string, unknown>)[`${stackName}Init`];
    const hasStackInit = typeof stackInitMethod === "function";

    const stackParent = new remote.Command(
      `${this.shortName}-delete-${stackName}-on-remove`,
      {
        connection: this.remoteConnection,
        create: interpolate`mkdir -p /opt/stacks/${stackName}/ && mkdir -p /opt/stacks-data/${stackName}/`,
        update: interpolate`mkdir -p /opt/stacks/${stackName}/ && mkdir -p /opt/stacks-data/${stackName}/`,
        delete: interpolate`rm -rf /opt/stacks/${stackName}`,
      },
      {
        parent: this,
        dependsOn: dependsOn,
        deleteBeforeReplace: true,
      },
    );

    // Removing a stack used to leave it running. When a stack leaves the
    // program (deleted from the repo, or given an .ignore), Pulumi deletes its
    // resources, and the only delete that reached the host was stackParent's
    // `rm -rf /opt/stacks/<stack>`. The files went, and the containers kept
    // running under a project Dockge no longer lists. That is how hermes and
    // llama-agent outlived their .ignore on celestia (removed by hand on
    // 2026-10-01).
    //
    // This Command exists only for its delete, which removes the stack's
    // containers and networks by Compose's project label. The project is named
    // after the stack's directory, since no compose.yaml here sets a top-level
    // `name:`. Volumes, and the bind mounts under /opt/stacks-data, are left
    // alone: a stack's data is not what is being removed.
    //
    // It must fire on a real removal and on nothing else:
    //   - It acts only once compose.yaml is gone. Every file copy below depends
    //     on this Command, so a real removal deletes them first and the check
    //     passes. Replacing this Command alone, as an SSH credential rotation
    //     changing `connection` would, finds the file still there and does
    //     nothing.
    //   - Its other inputs are fixed strings, so nothing else replaces it.
    //
    // Deliberately NOT a `docker compose down` on the compose Command. That
    // Command is deleteBeforeReplace, so its delete runs on every config change,
    // and a down there would stop the whole stack on each edit.
    const teardown = Array.from(files.keys()).includes("compose.yaml")
      ? new remote.Command(
          `${this.shortName}-${stackName}-teardown`,
          {
            connection: this.remoteConnection,
            create: "true",
            delete: interpolate`if [ -e /opt/stacks/${stackName}/compose.yaml ]; then echo "${stackName}: compose.yaml is still in place, so this is not a removal; leaving the stack running"; exit 0; fi; ids=$(docker ps -aq --filter label=com.docker.compose.project=${stackName}); if [ -n "$ids" ]; then docker rm -f $ids; fi; nets=$(docker network ls -q --filter label=com.docker.compose.project=${stackName}); if [ -n "$nets" ]; then docker network rm $nets || true; fi`,
          },
          { parent: stackParent },
        )
      : undefined;

    const definitions = Array.from(files.entries()).filter(([relativeFilePath]) => relativeFilePath === "definition.yaml");
    const others = Array.from(files.entries()).filter(([relativeFilePath]) => relativeFilePath !== "definition.yaml");

    const waitForApplications = output(definitions)
      .apply(defs =>
        defs.map(([, absoluteFilePath]) => {
          const content = output(readFile(absoluteFilePath, "utf-8"));
          const replacedContent = replacements.reduce((p, r) => r(p, absoluteFilePath), content);
          // intercept definition file and create the client id / client secret and inject that into the yaml.
          return replacedContent.apply(content => {
            const docs = yaml.parseAllDocuments(content);
            if (!docs || "empty" in docs) {
              return [];
            }
            return docs.map(doc => this.args.host.applicationManager.createApplication(this.cluster.key.apply(key => withSharedTechnitiumLogin(key, doc.toJS() as unknown as ApplicationDefinitionSchema))));
          });
        }),
      )
      .apply(z => output(z))
      .apply(z => z.flat().map(z => z));

    // The teardown goes in here so every file copy depends on it. At removal
    // they are deleted before it, which is what its compose.yaml check relies on.
    dependsOn = all([dependsOn, waitForApplications]).apply(([a, b]) => [...a, ...b.map(z => z.app), ...(teardown ? [teardown] : [])]);

    const _triggers = [];

    for (const [relativeFilePath, absoluteFilePath] of others) {
      const content = output(readFile(absoluteFilePath, "utf-8"));
      const file = relativeFilePath;
      // Name the document: an unresolved reference reports WHICH file and which
      // line, instead of leaving you to grep the whole tree for a scheme.
      const replacedContent = replacements.reduce((p, r) => r(p, absoluteFilePath), content);

      if (file.endsWith("init.sh")) {
        hasInit = true;
      } else if (file.endsWith("compose.yaml")) {
        hasCompose = true;

        const stackUsers = replacedContent.apply(content => {
          try {
            const parsed = yaml.parse(content);
            return [
              ...new Set(
                Object.values((parsed?.services ?? {}) as Record<string, any>)
                  .map((svc: any) => svc?.user)
                  .filter(Boolean) as string[],
              ),
            ];
          } catch {
            return [] as string[];
          }
        });

        const chownCmd = stackUsers.apply(users => (users.length > 0 ? users.flatMap(u => [`chown -R ${u} /opt/stacks-data/${stackName}`, `chown -R ${u} /opt/stacks/${stackName}`]).join(" && ") : "true"));

        const chownName = `${this.shortName}-${stackName}-chown-stack`;
        const chownStack = new remote.Command(
          chownName,
          {
            connection: this.remoteConnection,
            create: chownCmd,
            update: chownCmd,
          },
          { parent: stackParent, dependsOn: [stackParent] },
        );
        copyFiles.push(chownStack);
        composeTriggers.push({ key: chownName, id: chownStack.id });

        const tailscaleServices: Resource[] = [];
        const hostRegex = /Host\(`(.*?)`\)/g;

        all([replacedContent, tailscaleDomain]).apply(([content, tailscaleDomain]) => {
          // Traefik rules are scraped out of the RAW compose text, so a `#` comment
          // that merely MENTIONS a Host(`...`) rule is indistinguishable from a real
          // label. docker/_common/prometheus/compose.yaml does exactly that: its
          // comment explains this very scan and writes ``Host(`...${tailscaleDomain}`)``
          // as prose, where `...` is an English ellipsis. That got scraped as a literal
          // hostname, and stripping the domain off `...<domain>` left `..`, which the
          // tailnet rejects at create time:
          //
          //   error: Failed to create Service: ".." is not a valid DNS label (400)
          //
          // It failed home-operations, ocracoke AND gulf-of-mexico -- every stack with a
          // dockge host -- because the offending file is in _common and ships to all of
          // them. Drop whole-line comments before scanning.
          //
          // Deliberately only whole-line comments. A trailing `#` cannot be cut blindly:
          // the Host() sits ahead of it in the value, and `#` is legal inside a Traefik
          // rule string, so cutting at the first `#` would corrupt real labels.
          const scannable = content
            .split("\n")
            .filter(line => !/^\s*#/.test(line))
            .join("\n");
          const hosts = new Set<string>(Array.from(scannable.matchAll(hostRegex)).map(z => z[1]));

          // A stack running its own tailscale sidecar (network_mode: service:tailscale) joins
          // the tailnet under a dedicated identity, not the DockgeLxc host's own address — the
          // generic CNAME-to-host record below would point clients at the wrong IP, so skip it.
          const hasTailscaleSidecar = (() => {
            try {
              const parsed = yaml.parse(content);
              return Object.values((parsed?.services ?? {}) as Record<string, any>).some((svc: any) => typeof svc?.image === "string" && svc.image.startsWith("tailscale/tailscale"));
            } catch {
              return false;
            }
          })();

          // `x-dns`: per-hostname CNAME target overrides. By default every non-tailnet
          // Host() name becomes a CNAME to THIS Dockge host; a name listed here
          // points at the given target instead. Added for authentik's VIP
          // (docs/authentik-active-active/PLAN.md phase 7), where the SSO names must
          // resolve to authentik-vip rather than to whichever site deployed them.
          //
          // Retargets, never retypes: the record stays a CNAME under the same
          // resource name, so changing a target is an in-place value update on
          // UniFi, Technitium and Cloudflare. Changing `type` would be
          // delete-then-create on two of the three (see StandardDns.ts).
          //
          // A key that matches no Host() rule is a hard error rather than a skip: a
          // typo here would otherwise leave a live SSO name on its old target with
          // nothing to say so.
          const dnsTargets = (() => {
            let parsed: any;
            try {
              parsed = yaml.parse(content);
            } catch {
              return new Map<string, string>();
            }
            const block = parsed?.["x-dns"];
            if (block === undefined || block === null) return new Map<string, string>();
            if (typeof block !== "object" || Array.isArray(block)) {
              throw new Error(`${stackName}: x-dns must be a mapping of hostname -> CNAME target.`);
            }
            const targets = new Map<string, string>();
            for (const [name, target] of Object.entries(block)) {
              if (typeof target !== "string" || target.length === 0) {
                throw new Error(`${stackName}: x-dns["${name}"] must be a non-empty hostname string.`);
              }
              if (!hosts.has(name)) {
                throw new Error(`${stackName}: x-dns names "${name}", which no Host() rule in this stack declares. Known: ${[...hosts].join(", ")}.`);
              }
              if (name.indexOf(tailscaleDomain) > -1) {
                throw new Error(`${stackName}: x-dns cannot retarget "${name}" -- tailnet names are Tailscale services, not DNS records.`);
              }
              targets.set(name, target);
            }
            return targets;
          })();

          for (const host of hosts) {
            if (host.indexOf(tailscaleDomain) > -1) {
              // this is a service domain
              const service = host.replace(`.${tailscaleDomain}`, "");

              // Belt to the comment-stripping brace above. A `${VAR}` that renders
              // EMPTY in a Host() rule collapses to a bare dot, and every such name
              // survives all the way to the Tailscale API before being rejected --
              // which fails the entire stack, not just the one bad service. Catch it
              // here so a single malformed rule cannot take out every other service on
              // the host, and say so loudly rather than skipping in silence: an empty
              // variable is a real bug in the compose file, just not one worth halting
              // a deploy over.
              if (!/^[a-z0-9]([a-z0-9-]*[a-z0-9])?$/i.test(service)) {
                log.warn(
                  `Skipping tailnet service for Host(\`${host}\`): the derived name "${service}" is not a valid DNS label, so Tailscale would reject it (400) and fail this whole stack. Look for a \${VAR} that rendered empty in that rule.`,
                  this,
                );
                continue;
              }

              log.info(`Creating Tailscale DNS entry for service ${service}`, this);

              // A SHARED service is advertised by several hosts under ONE name
              // (docker/_common/garage's `garage-s3` / `garage-admin`), which
              // makes it a Tailscale VIP: one name, whichever advertiser is up.
              //
              // The `tailscale.Service` object is global to the tailnet, but
              // this code runs once per SITE STACK — so creating it here would
              // have three stacks (home, gulf-of-mexico, ocracoke) each own the
              // same object. With `deleteBeforeReplace` and
              // `replaceOnChanges: ["*"]` below, they would take turns deleting
              // and recreating it, tearing down the other hosts' advertisement
              // every time any site stack ran. That is the same armed-delete
              // shape that took DNS out twice (components/StandardDns.ts).
              //
              // So for these, ONE owner creates the object —
              // stacks/system/garage.ts — and every host still runs
              // `tailscale serve` below to advertise it. Ordering: the system
              // stack must have created the service before a host can advertise
              // it; a site stack that runs first fails on that command and
              // converges on the next pass.
              if (!SHARED_TAILSCALE_SERVICES.has(service)) {
                copyFiles.push(
                  new tailscale.Service(
                    `${stackName}-tailscale-service-${service}`,
                    {
                      name: `svc:${service}`,
                      ports: ["tcp:443"],
                      tags: [Tailscale.tag.dockge, Tailscale.tag.apps],
                      comment: `External service for ${service} (${host})`,
                    },
                    {
                      parent: this,
                      dependsOn: tailscaleServices,
                      deleteBeforeReplace: true,
                      provider: this.args.globals.tailscaleProvider,
                      replaceOnChanges: ["*"],
                    },
                  ),
                );
              }

              const tailscaleServe = new remote.Command(
                `${stackName}-tailscale-serve-${service}`,
                {
                  connection: this.remoteConnection,
                  create: interpolate`tailscale serve  --service=svc:${service} --yes --https=443 127.0.0.1:8443`,
                  update: interpolate`tailscale serve  --service=svc:${service} --yes --https=443 127.0.0.1:8443`,
                  delete: interpolate`tailscale serve clear svc:${service}`,
                },
                {
                  parent: this,
                  dependsOn: tailscaleServices,
                  deleteBeforeReplace: true,
                },
              );

              this.monitor.addService(`svc:${service}`);

              copyFiles.push(tailscaleServe);

              continue;
            }

            if (hasTailscaleSidecar) {
              continue;
            }

            copyFiles.push(
              StandardDns.create(
                `${stackName}-dns-${host.replace(/\./g, "_")}`,
                {
                  hostname: host,
                  ipAddress: this.tailscaleIpAddress,
                  type: "CNAME",
                  record: dnsTargets.get(host) ?? this.hostname,
                },
                this.args.globals,
                {
                  parent: this.dockerParent,
                  // protect: stackName === "adguard",
                },
              ),
            );
          }
        });
      } else if (file === "definition.yaml") {
        continue;
      }

      const copyName = `${this.shortName}-${stackName}-${file.replace(/\//g, "-")}-copy-file`;
      const copy = copyFileToRemote(copyName, {
        connection: this.remoteConnection,
        remotePath: interpolate`/opt/stacks/${stackName}/${file}`,
        content: replacedContent,
        // The source path is a trigger because provenance matters on its own:
        // the same remotePath can be fed by docker/_common/<stack>/… or by the
        // host-specific docker/<host>/<stack>/… override, and a switch between
        // the two is a real change even when the bytes are identical.
        //
        // It must be relative to `dockerPath`, never absolute. An absolute path
        // encodes WHERE THE REPO IS CHECKED OUT, which differs per machine —
        // state written from a checkout at /share/source and a run from
        // ~/Development/... disagree on every single file, and each run replaces
        // all ~100 of them back and forth forever while `triggers[0]` (the
        // content hash) sits there unchanged, proving nothing actually differs.
        triggers: [replacedContent, relative(dockerPath, absoluteFilePath)],
        parent: stackParent,
        dependsOn: dependsOn,
      });
      copyFiles.push(copy);
      composeTriggers.push({ key: copyName, id: copy.id });
    }

    // The postgres stack's .env-local is GENERATED — the union of every
    // stack's x-postgres declaration plus databases.yaml, rendered by
    // collectPostgresTenants(). Deliberately the same resource name a disk
    // copy of the file used to get, so history is continuous with the era
    // when hosts committed it by hand (collectPostgresTenants errors on a
    // committed one before this point can be reached).
    if (stackName === "postgres" && postgres.envLocal) {
      const envLocalName = `${this.shortName}-${stackName}-.env-local-copy-file`;
      const envLocalCopy = copyFileToRemote(envLocalName, {
        connection: this.remoteConnection,
        remotePath: interpolate`/opt/stacks/${stackName}/.env-local`,
        content: postgres.envLocal,
        // Provenance marker, filling the slot the disk copies use for their
        // repo-relative source path.
        triggers: ["generated:.env-local"],
        parent: stackParent,
        dependsOn: dependsOn,
      });
      copyFiles.push(envLocalCopy);
      composeTriggers.push({ key: envLocalName, id: envLocalCopy.id });
    }

    if (hasCompose) {
      // If the stack has an init.sh, run it before docker compose.
      // init.sh is designed to be idempotent and is always executed.
      const composeDeps: Input<Resource>[] = [...copyFiles];
      if (hasInit) {
        const initCommand = new remote.Command(
          `${this.shortName}-${stackName}-init`,
          {
            connection: this.remoteConnection,
            triggers: [Date.now()], // always run
            create: interpolate`cd /opt/stacks/${stackName} && bash init.sh`,
          },
          {
            // Snapshot, not the live array. Pulumi reads `dependsOn` inside an
            // async prepare step, so passing `copyFiles` by reference let it
            // pick up whatever the tailscale/DNS resources built inside the
            // `.apply()` above had managed to push by then — a set that varied
            // per run and was never something to rely on. Those resources are
            // registered strictly after this point in every run, so the honest
            // dependency set is the file copies, and only those.
            parent: stackParent,
            dependsOn: [...copyFiles],
            deleteBeforeReplace: true,
          },
        );
        composeDeps.push(initCommand);
      }

      const compose = new remote.Command(
        `${this.shortName}-${stackName}-compose`,
        {
          connection: this.remoteConnection,
          // Positional: Pulumi diffs this array slot by slot, so the ORDER is load-bearing,
          // not just the contents. A pure reshuffle shows up as a diff on `triggers[n]`
          // with inputDiff:false and replaces this command, and `deleteBeforeReplace` +
          // `docker compose up -d` means that restarts a healthy stack.
          //
          // So it is built from `composeTriggers` rather than from `copyFiles` directly:
          // every entry carries its Pulumi resource name and the array is sorted by it,
          // making the order a property of WHICH resources exist rather than of when they
          // were constructed. getStackFiles() sorting its glob results is what keeps the
          // construction order sane; this is what keeps the plan from depending on it.
          //
          // Plain codepoint order, NOT localeCompare — that would make the plan depend on
          // the runner's locale.
          triggers: [...composeTriggers].sort((a, b) => (a.key < b.key ? -1 : a.key > b.key ? 1 : 0)).map(t => t.id),
          create: interpolate`cd /opt/stacks/${stackName} && docker compose -f compose.yaml build && docker compose -f compose.yaml up -d && docker compose -f compose.yaml start`,
        },
        {
          parent: stackParent,
          dependsOn: all([waitForApplications, dependsOn]).apply(([waitForApplicationsDeps, dependsOnDeps]) => [...waitForApplicationsDeps.map(z => z.app), ...dependsOnDeps, ...composeDeps]),
          deleteBeforeReplace: true,
        },
      );

      if (hasStackInit) {
        (stackInitMethod as (this: DockgeLxc, dependsOn: Input<Resource>[]) => unknown).call(this, [compose]);
      }

      return waitForApplications.apply(applications => ({
        name: stackName,
        path,
        compose,
        applications,
      }));
    }
    return waitForApplications.apply(applications => ({
      name: stackName,
      path,
      applications,
    }));
  }
}

/**
 * Every regular file under `dir`, as absolute paths, dotfiles and dot-directories
 * included. A missing directory (most stacks have no `_common/<stack>`) is empty.
 */
async function listFilesRecursive(dir: string): Promise<string[]> {
  try {
    const entries = await readdir(dir, { recursive: true, withFileTypes: true });
    return entries.filter(entry => entry.isFile()).map(entry => resolve(entry.parentPath, entry.name));
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === "ENOENT") return [];
    throw error;
  }
}

function replaceVariable(key: RegExp, value: Input<string>) {
  return (input: Input<string>) => all([value, input]).apply(([v, i]) => i.replace(key, v));
}

function _incrementLastOctet(ip: TailscaleIp): TailscaleIp {
  const parts = ip.split(".");
  const lastOctet = Number(parts[3]) + 1;
  return `${parts[0]}.${parts[1]}.${parts[2]}.${lastOctet}` as TailscaleIp;
}

export function getDockageProperties(instance: DockgeLxc) {
  return output({
    tailscale: {
      ipAddress: instance.tailscaleIpAddress,
      hostname: instance.tailscaleHostname,
    },
    hostname: instance.hostname,
    ipAddress: instance.ipAddress,
    remoteConnection: instance.remoteConnection!,
  });
}

function _tryGetService(name: string, globals: GlobalResources) {
  try {
    return tailscale.getServiceOutput({ name: `svc:${name}` }, { provider: globals.tailscaleProvider }).apply(z => (z ? z : undefined));
  } catch (_error) {
    return output(undefined);
  }
}
