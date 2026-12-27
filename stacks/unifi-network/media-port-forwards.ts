/**
 * WAN port forwards for the equestria apps that take inbound peer connections:
 * qBittorrent (BitTorrent, TCP and UDP) and slskd (Soulseek, TCP).
 *
 * Each app advertises its own listen port to its peers, so the WAN port has to
 * BE that port: a forward from any other WAN port would point peers at a port
 * nobody answers. The port and the LoadBalancer IP are therefore read off the
 * app's LoadBalancer Service on every run, not written here. The values live
 * in kubernetes/flux/meta/cluster-secrets.sops.yaml (QBITTORRENT_IP /
 * QBITTORRENT_PORT, SLSKD_IP / SLSKD_PORT): the ports are random and kept out
 * of this public repo, and they are marked secret below so the Stack's logs
 * don't print them either.
 *
 * A Service that can't be read, has no LoadBalancer address yet, sits outside
 * the home LAN or disagrees with itself on the port fails the run instead of
 * skipping it. A skip would plan the forward's delete and cut the app off from
 * its peers with nothing to say why; failing keeps the last forward in place.
 *
 * Changing a port is a Flux change first (the app restarts on the new port),
 * then this stack's next resync moves the forward. Inbound peers are refused
 * for those few minutes, which BitTorrent and Soulseek both ride out.
 */

import * as kubernetes from "@kubernetes/client-node";
import * as pulumi from "@pulumi/pulumi";
import * as unifi from "@pulumiverse/unifi";
import CIDRMatcher from "cidr-matcher";
import { Tailscale } from "../../components/constants.ts";
import type { GlobalResources } from "../../components/globals.ts";

type ForwardProtocol = "tcp" | "udp" | "tcp_udp";

interface MediaPortForward {
  /** The rule's name on the gateway, and its Pulumi resource name. */
  name: string;
  /** The app's LoadBalancer Service in the equestria cluster. */
  service: { namespace: string; name: string };
  protocol: ForwardProtocol;
}

const MEDIA_PORT_FORWARDS: readonly MediaPortForward[] = [
  { name: "qbittorrent", service: { namespace: "equestria", name: "qbittorrent-bittorrent" }, protocol: "tcp_udp" },
  // slskd is disabled (not in downloads/kustomization.yaml), so its WAN port
  // stays closed rather than forwarding to nothing. Uncomment it in the same
  // change that re-enables the app; SLSKD_PORT is still in cluster-secrets.
  // { name: "slskd", service: { namespace: "equestria", name: "slskd-soulseek" }, protocol: "tcp" },
];

interface ForwardTarget {
  ip: string;
  port: string;
}

export function configureMediaPortForwards(globals: GlobalResources) {
  const parent = new pulumi.ComponentResource("custom:unifi:MediaPortForwards", "media-port-forwards", {});
  const targets = readForwardTargets(globals);

  return MEDIA_PORT_FORWARDS.map(forward => {
    const target = targets.apply(all => all[forward.name]);
    const port = pulumi.secret(target.apply(t => t.port));
    return new unifi.port.Forward(
      forward.name,
      {
        name: forward.name,
        portForwardInterface: "wan",
        protocol: forward.protocol,
        srcIp: "any",
        dstPort: port,
        fwdIp: target.apply(t => t.ip),
        fwdPort: port,
      },
      { provider: globals.unifiProvider, parent },
    );
  });
}

function readForwardTargets(globals: GlobalResources): pulumi.Output<Record<string, ForwardTarget>> {
  return globals.store.getKubernetesClusters().apply(async clusters => {
    const equestria = clusters.find(cluster => cluster.key === "equestria");
    if (!equestria) throw new Error("media-port-forwards: no `equestria` cluster in the store; refusing to touch the media port forwards");
    const config = new kubernetes.KubeConfig();
    config.loadFromString(equestria.kubeConfig);
    const core = config.makeApiClient(kubernetes.CoreV1Api);

    const entries = await Promise.all(MEDIA_PORT_FORWARDS.map(async forward => [forward.name, forwardTarget(forward, await core.readNamespacedService(forward.service))] as const));
    return Object.fromEntries(entries);
  });
}

function forwardTarget(forward: MediaPortForward, service: kubernetes.V1Service): ForwardTarget {
  const where = `media-port-forwards: ${forward.service.namespace}/${forward.service.name}`;
  if (service.spec?.type !== "LoadBalancer") throw new Error(`${where} is a ${service.spec?.type ?? "typeless"} Service, not a LoadBalancer`);

  const ip = service.status?.loadBalancer?.ingress?.[0]?.ip;
  if (!ip) throw new Error(`${where} has no LoadBalancer address yet; its forward is left as it is`);
  if (!new CIDRMatcher([Tailscale.subnets.home]).contains(ip)) throw new Error(`${where} is at ${ip}, outside the home LAN; the gateway cannot forward to it`);

  // The forward maps one WAN port to the same LAN port, so every port the
  // Service publishes must be that one port, on the protocols the forward
  // carries. The values themselves stay out of these messages.
  const ports = service.spec.ports ?? [];
  const numbers = new Set(ports.map(p => p.port));
  if (numbers.size !== 1) throw new Error(`${where} publishes ${numbers.size} distinct ports; a media forward needs exactly one`);
  if (ports.some(p => p.targetPort !== undefined && String(p.targetPort) !== String(p.port))) {
    throw new Error(`${where} maps its port to a different targetPort; the app would advertise a port the forward doesn't open`);
  }
  const protocols = new Set(ports.map(p => (p.protocol ?? "TCP").toLowerCase()));
  const wanted = forward.protocol === "tcp_udp" ? ["tcp", "udp"] : [forward.protocol];
  const missing = wanted.filter(p => !protocols.has(p));
  if (missing.length > 0) throw new Error(`${where} does not publish ${missing.join(" and ")}, which its ${forward.protocol} forward expects`);

  return { ip, port: String([...numbers][0]) };
}
