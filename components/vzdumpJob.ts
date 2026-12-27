/**
 * A scheduled Proxmox backup (vzdump) of one guest, and a daily check that a
 * recent backup really exists.
 *
 * The job is an ordinary Proxmox backup job (Datacenter -> Backup). The check is
 * a systemd timer on the Proxmox host that looks at the age of the newest
 * finished archive and reports the answer to Gatus every day.
 *
 * Why the archive's age, and not a vzdump hook script: a hook runs only once a
 * job is under way, and alpha-site's earlier attempts all died before that
 * ("could not activate storage"). A hook would have said nothing. Gatus cannot
 * fill that gap either: it restarts its missed-heartbeat clock on every config
 * reload, so only an explicit failure goes red dependably. vzdump renames an
 * archive to its final name when it is complete, so a half-written one does not
 * count.
 */
import * as proxmox from "@muhlba91/pulumi-proxmoxve";
import type { ExternalEndpoint } from "@openapi/application-definition.js";
import { remote } from "@pulumi/command";
import { ComponentResource, output, type Resource } from "@pulumi/pulumi";
import type { GlobalResources } from "./globals.ts";
import { addUptimeGatus, toGatusKey } from "./helpers.ts";
import type { ProxmoxHost } from "./ProxmoxHost.ts";
import { renderVzdumpCheck } from "./vzdumpCheck.ts";

export const VZDUMP_GATUS_GROUP = "Proxmox Guest Backups";

export interface VzdumpJobArgs {
  globals: GlobalResources;
  host: ProxmoxHost;
  /** An LXC's id. The check looks for `vzdump-lxc-<id>-*`. */
  vmId: number;
  /** An existing Proxmox storage on the host with `backup` in its content types. */
  storage: string;
  /** systemd calendar format, in the host's time zone. */
  schedule: string;
  /** Proxmox retention, e.g. `{ "keep-weekly": "4" }`. It prunes manual backups of the guest too, unless they are protected. */
  pruneBackups: Record<string, string>;
  /** The check fails when the newest archive is older than this. */
  maxAgeDays: number;
}

export class VzdumpJob extends ComponentResource {
  constructor(name: string, args: VzdumpJobArgs, parent: Resource) {
    super("home:proxmox:VzdumpJob", name, {}, { parent });
    const cro = { parent: this };

    const job = new proxmox.backup.Job(
      `${name}-vzdump`,
      {
        resourceId: name,
        node: args.host.name,
        vmids: [`${args.vmId}`],
        storage: args.storage,
        schedule: args.schedule,
        enabled: true,
        // `stop` keeps the guest down for the whole copy, 23 minutes on
        // alpha-site. `suspend` copies it while it runs, then freezes it only
        // for a second pass over what changed. `snapshot` needs a storage that
        // can snapshot a container, and a raw image on a directory cannot.
        mode: "suspend",
        compress: "zstd",
        // One thread: gentle on a small host that already runs hot.
        zstd: 1,
        pruneBackups: args.pruneBackups,
        // A job missed while the host was off waits for its next slot, so a
        // backup never starts in the middle of a boot.
        repeatMissed: false,
        notesTemplate: "{{guestname}} scheduled",
        comment: "Managed by Pulumi (components/vzdumpJob.ts)",
      },
      { ...cro, provider: args.host.pveProvider },
    );

    const token = toGatusKey(VZDUMP_GATUS_GROUP, name);
    const endpoint: ExternalEndpoint = {
      enabled: true,
      name,
      group: VZDUMP_GATUS_GROUP,
      token,
      heartbeat: { interval: "25h" },
      alerts: [{ type: "pushover", enabled: true, "success-threshold": 1, "failure-threshold": 1, "minimum-reminder-interval": "24h" }],
    };
    addUptimeGatus(`vzdump-${name}`, args.globals, { "external-endpoints": [endpoint] }, this);

    const check = output(args.globals.searchDomain).apply(domain =>
      renderVzdumpCheck({ name, vmId: args.vmId, dumpDir: `/mnt/pve/${args.storage}/dump`, maxAgeDays: args.maxAgeDays, uptimeUrl: `https://uptime.${domain}`, token }),
    );
    new remote.Command(
      `${name}-vzdump-check`,
      {
        connection: args.host.remoteConnection,
        create: check.install,
        update: check.install,
        delete: check.uninstall,
      },
      { ...cro, dependsOn: [job] },
    );
  }
}
