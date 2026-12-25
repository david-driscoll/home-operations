/**
 * `svc:dns-primary`: one stable tailnet name for the Technitium cluster primary
 * (docs/plans/technitium-primary-alpha-site.md, phase 1).
 *
 * The writers -- Pulumi's technitium provider (components/globals.ts) and
 * external-dns's RFC2136 updates -- talk to the primary by name. Today that name
 * is a node's own (`dns-celestia`), so moving the primary means repointing every
 * writer at once. A VIP service decouples them: whichever node is primary
 * advertises it, and the writers never change again.
 *
 * WHO DOES WHAT
 *   - This file creates the service object in the tailnet and makes `tag:dns`
 *     its auto-approver. Without the approver an advertisement waits for a
 *     click in the admin console: the live policy approves services for
 *     `tag:dns` only by name (there is no tag-level `tag:dns` entry), so the
 *     name has to be listed. `setService` only ever ADDS to
 *     autoApprovers.services, which acl-manager.ts otherwise passes through
 *     from the live policy, so removing it later is a hand edit.
 *   - The primary's technitium-ts sidecar advertises it through
 *     TS_SERVE_CONFIG (docker/_common/technitium). Not in this change.
 *   - The `dns-primary` egress Service in
 *     kubernetes/apps/tailscale-system/services/bootstrap.yaml carries it into
 *     the cluster. Not in this change either.
 *
 * TAGS AND GRANTS. A VIP is matched in grants by its own tags, so tagging it
 * `tag:dns` gives it exactly the grants the dns-* nodes already have:
 * `default-dns` (tcp/udp 53, 853, 443 from every member and tag) and the
 * tcp:53443 grants from tag:dns, tag:dockge, tag:proxmox and tag:management.
 * tag:management is what the cluster's `tailnet-inbound` egress proxies carry,
 * which is how operator workspace pods reach the admin API. Services are TCP
 * only, so the VIP serves tcp:53 (RFC2136 and AXFR both ride TCP; external-dns
 * dials TCP) and tcp:53443, not udp:53.
 *
 * protect + retainOnDelete: once the writers point here, deleting the service
 * strands every stack -- globals.ts pings the Technitium API while constructing
 * GlobalResources, so no stack, this one included, could run to recreate it.
 */
import * as tailscale from "@pulumi/tailscale";
import { Tailscale } from "components/constants.ts";
import type { GlobalResources } from "components/globals.ts";

export const DNS_PRIMARY_PORTS = ["tcp:53", "tcp:53443"];

export function createDnsPrimaryService(globals: GlobalResources): tailscale.Service {
  return new tailscale.Service(
    "dns-primary",
    {
      name: Tailscale.services.dnsPrimary,
      comment: "The Technitium cluster primary, wherever it runs (docs/plans/technitium-primary-alpha-site.md)",
      ports: DNS_PRIMARY_PORTS,
      tags: [Tailscale.tag.dns],
    },
    { provider: globals.tailscaleProvider, protect: true, retainOnDelete: true },
  );
}
