/**
 * The tailscale serve config each Dockge host's technitium-ts sidecar loads from
 * TS_SERVE_CONFIG (docker/_common/technitium), which is how the host that holds
 * `svc:dns-primary` advertises it (docs/plans/technitium-primary-alpha-site.md).
 *
 * One host gets the service; every other host gets `{}`. Never an empty file:
 * containerboot skips an empty file and keeps serving whatever it loaded
 * before, so a host losing the VIP would carry on advertising it.
 *
 * Built here rather than in the repo's docker tree because the handler is keyed
 * by the VIP's full tailnet name, and the tailnet name never lands in git. It
 * reaches the file as the `${TECHNITIUM_SERVE_CONFIG}` substitution DockgeLxc
 * makes on every host, so no host can render a literal `${...}`.
 *
 * WHY THIS SHAPE
 *   - 53 is a plain TCP forward to Technitium in the same network namespace.
 *     RFC2136 updates and zone transfers are TCP (external-dns dials TCP); a
 *     VIP serves TCP only, so there is no UDP 53 on it.
 *   - 53443 is HTTPS, terminated by tailscaled with a certificate for
 *     `dns-primary.<tailnet>`, proxied to Technitium's own HTTPS listener.
 *     `https+insecure` because Technitium's certificate names
 *     `<cluster>.dns.<root domain>`, not 127.0.0.1. It is HTTPS from the first
 *     deploy on purpose: containerboot treats changing a port's serve type
 *     (TCP forward to HTTPS, or back) as fatal and exits.
 */
import { Tailscale } from "components/constants.ts";

export const TECHNITIUM_DNS_PORT = 53;
export const TECHNITIUM_ADMIN_PORT = 53443;

/**
 * The Technitium cluster primary, as a `clusters/` key. Everything that follows
 * the primary reads it from here: which host advertises `svc:dns-primary`
 * (DockgeLxc), which host owns the shared login (technitiumLogin.ts) and which
 * login the cluster presents (stacks/unifi-network/technitium-login.ts).
 *
 * It doesn't move the primary. Promote the new node first, then change this:
 * bootstrap/RUNBOOK.md, "Scenario F". It has to be a Dockge host.
 */
export const TECHNITIUM_PRIMARY_CLUSTER = "alpha-site";

/** The VIP's own tailnet name, e.g. `dns-primary.<tailnet>`. */
export function dnsPrimaryHostname(tailscaleDomain: string): string {
  return `${Tailscale.services.dnsPrimary.replace(/^svc:/, "")}.${tailscaleDomain}`;
}

export function technitiumServeConfig(isPrimary: boolean, tailscaleDomain: string): string {
  if (!isPrimary) {
    return "{}\n";
  }
  if (!tailscaleDomain) {
    throw new Error("technitiumServeConfig: the tailnet name is empty, so the svc:dns-primary handler would have no host");
  }
  const config = {
    Services: {
      [Tailscale.services.dnsPrimary]: {
        TCP: {
          [TECHNITIUM_DNS_PORT]: { TCPForward: `127.0.0.1:${TECHNITIUM_DNS_PORT}` },
          [TECHNITIUM_ADMIN_PORT]: { HTTPS: true },
        },
        Web: {
          [`${dnsPrimaryHostname(tailscaleDomain)}:${TECHNITIUM_ADMIN_PORT}`]: {
            Handlers: { "/": { Proxy: `https+insecure://127.0.0.1:${TECHNITIUM_ADMIN_PORT}` } },
          },
        },
      },
    },
  };
  return `${JSON.stringify(config)}\n`;
}
