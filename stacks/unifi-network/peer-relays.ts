/**
 * The home Tailscale peer relays' own addresses, which the AT&T drop rules
 * (tailscale-drop-firewall-rule.ts) must leave reachable: those rules exist to
 * push AT&T devices onto the relays, so blocking the relays too would leave
 * them no path at all.
 *
 * A relay counts as "home" when one of its Tailscale endpoints is on the Home
 * IPv4 range. That is the only anchor: Home's public IPv6 is the ISP's
 * delegated /64 (home-ipv6.ts), which can be renumbered at any time and is not
 * in any config this stack reads. A host on the Home LAN numbers itself from
 * that prefix by SLAAC, though, so the global IPv6 addresses a home relay
 * reports ARE its addresses in Home's prefix. Its ULA and link-local ones are
 * left out: nothing on the internet can reach them, so there is nothing to
 * except.
 *
 * Pure, so `node --test` covers it.
 */

import { isIPv4, isIPv6 } from "node:net";
import CIDRMatcher from "cidr-matcher";

/** One `host:port` entry from a device's `clientConnectivity.endpoints`. */
export interface TailscaleEndpoint {
  ip: string;
  port: number;
}

/** The slice of a Tailscale device this module reads. */
export interface RelayCandidate {
  tags?: string[];
  clientConnectivity?: { endpoints?: string[] };
}

/** Every address of the home peer relays, per IP family, deduplicated and sorted so rule inputs stay stable. */
export interface PeerRelayAddresses {
  ipv4: string[];
  ipv6: string[];
}

/** Split `1.2.3.4:41641` or `[2001:db8::1]:41641` into address and port. */
export function parseEndpoint(endpoint: string): TailscaleEndpoint {
  const separator = endpoint.lastIndexOf(":");
  return {
    ip: endpoint.substring(0, separator).replace("[", "").replace("]", ""),
    port: +endpoint.substring(separator + 1),
  };
}

/** The first hextet of a global unicast IPv6 address is in 2000::/3. */
const GLOBAL_UNICAST_MASK = 0xe000;
const GLOBAL_UNICAST_PREFIX = 0x2000;

/** True for an IPv6 address in 2000::/3, the only range reachable from the internet. */
export function isGlobalUnicastIpv6(ip: string): boolean {
  if (!isIPv6(ip)) return false;
  const firstHextet = ip.startsWith("::") ? 0 : Number.parseInt(ip.split(":")[0]!, 16);
  return (firstHextet & GLOBAL_UNICAST_MASK) === GLOBAL_UNICAST_PREFIX;
}

/**
 * The addresses of every device tagged `relayTag` that is on Home: its
 * endpoints on `homeIpv4Cidrs`, and its global IPv6 endpoints. A relay with no
 * Home IPv4 endpoint is elsewhere and contributes nothing, in either family.
 */
export function homePeerRelayAddresses(devices: RelayCandidate[], relayTag: string, homeIpv4Cidrs: string[]): PeerRelayAddresses {
  const home = new CIDRMatcher(homeIpv4Cidrs);
  const ipv4 = new Set<string>();
  const ipv6 = new Set<string>();
  for (const device of devices) {
    if (!device.tags?.includes(relayTag)) continue;
    const ips = (device.clientConnectivity?.endpoints ?? []).map(e => parseEndpoint(e).ip);
    const homeIpv4 = ips.filter(ip => isIPv4(ip) && home.contains(ip));
    if (homeIpv4.length === 0) continue;
    for (const ip of homeIpv4) ipv4.add(ip);
    for (const ip of ips.filter(isGlobalUnicastIpv6)) ipv6.add(ip.toLowerCase());
  }
  return { ipv4: [...ipv4].sort(), ipv6: [...ipv6].sort() };
}
