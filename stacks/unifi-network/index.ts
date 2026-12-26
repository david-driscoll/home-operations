import * as k8s from "@pulumi/kubernetes";
import * as pulumi from "@pulumi/pulumi";
import { GlobalResources } from "../../components/globals.ts";
import { assignTailscaleAcls } from "./acl-manager.ts";
import { createDnsPrimaryService } from "./dns-primary.ts";
import { KubernetesTailscaleAuthKeyComponent } from "./KubernetesTailscaleAuthKey.ts";
import { configureLocalDns } from "./local-dns.ts";
import { configureMediaPortForwards } from "./media-port-forwards.ts";
import { configureNetbirdHomeRelay } from "./netbird-relay.ts";
import { createRegionExitAuthKey } from "./region-exit-authkey.ts";
import { createTailnetEgressServices, discoverServerKinds } from "./tailnet-egress.ts";
import { configureTailscaleApiToken } from "./tailscale-api-token.ts";
import { createTailscaleAttDropFirewallRule } from "./tailscale-drop-firewall-rule.ts";
import { configureTechnitiumLogin } from "./technitium-login.ts";
import { configureTechnitiumMcpToken } from "./technitium-mcp-token.ts";
import { configureTechnitiumServerSettings } from "./technitium-settings.ts";
import { configureTechnitiumZones } from "./technitium-zone.ts";

const globals = new GlobalResources({}, {});
createTailscaleAttDropFirewallRule(globals);
const tailscaleAcls = assignTailscaleAcls(globals);
// The Technitium primary's VIP; its auto-approver is set in acl-manager.ts.
createDnsPrimaryService(globals);
configureLocalDns(globals);
configureTechnitiumZones(globals);
// The read-only Technitium MCP's user and token, with View on every zone.
configureTechnitiumMcpToken(globals);
configureNetbirdHomeRelay(globals);
configureMediaPortForwards(globals);
configureTechnitiumServerSettings(globals);
// The login every Technitium node presents: the primary's.
configureTechnitiumLogin(globals);
// Re-mints on every run of this stack (every 5 minutes,
// kubernetes/apps/pulumi/unifi-network/stack.yaml's resyncFrequencySeconds)
// -- see tailscale-api-token.ts's own header for why THIS stack, not
// stacks/system (stacks/vault, the other candidate then, is now part of it).
await configureTailscaleApiToken(globals);

// Per-cluster Tailscale auth keys (app + DNS), one Kubernetes Secret each in
// tailscale-system -- moved in from stacks/vault, which used to own every
// piece of Tailscale-adjacent Pulumi code that didn't already live here.
// See KubernetesTailscaleAuthKey.ts's own header for the enableSecretMutable
// provider option below: that component rewrites its Secrets in place on
// every TailnetKey rotation, and the provider's default immutable-Secret
// behavior would plan a REPLACE (a window where the Secret does not exist)
// for every one of those.
globals.store.getKubernetesClusters().apply(clusters => {
  for (const cluster of clusters) {
    const provider = new k8s.Provider(`${cluster.key}-tailscale-authkey-provider`, {
      kubeconfig: cluster.kubeConfig,
      enableSecretMutable: true,
      enableConfigMapMutable: true,
      upsertExistingObjects: true,
    });
    new KubernetesTailscaleAuthKeyComponent(cluster.key, {
      cluster,
      kubernetes: provider,
      globals,
      credentials: globals.tailscaleCredential,
    });
    // The region exits run on Equestria only (kubernetes/apps/netbird-system/region-exits).
    if (cluster.key === "equestria") {
      // After the ACL, which adds the key's tag.
      createRegionExitAuthKey(
        globals,
        provider,
        tailscaleAcls.apply(({ acl }) => acl),
      );
    }
  }
});

// The tailnet egress Services, in the cluster, derived from the same device list
// and the same port constants the ACL above is built from. See tailnet-egress.ts
// for what is deliberately NOT here (the seal path and the kube-apiserver hop,
// which stay hand-maintained in git so a bare-metal recovery needs only SOPS).
const egressParent = new pulumi.ComponentResource("custom:tailscale:TailnetEgress", "tailnet-egress", {});
globals.store.getKubernetesClusters().apply(clusters => {
  const equestria = clusters.find(cluster => cluster.key === "equestria");
  if (!equestria) {
    // Not an error worth failing the whole stack for -- the ACL and DNS work
    // above is independent of any cluster being reachable.
    pulumi.log.warn("No `equestria` cluster in the store — skipping the tailnet egress Services.", egressParent);
    return;
  }

  const provider = new k8s.Provider(`${equestria.key}-provider`, { kubeconfig: equestria.kubeConfig }, { parent: egressParent });

  return discoverServerKinds(globals).apply(serverKinds => createTailnetEgressServices({ globals, serverKinds }, { parent: egressParent, provider }));
});
