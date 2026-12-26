/**
 * The Technitium cluster's SSO settings, managed in code.
 *
 * Every node presents the login owned by the cluster primary
 * (components/technitiumLogin.ts). The primary's own stack creates it in
 * authentik and writes the credentials to OpenBao; this reads them and sets them
 * on the primary, and cluster sync carries them to the secondaries. It lives in
 * this stack because technitium-settings.ts already writes the other
 * cluster-wide settings from here, and because it re-runs every 5 minutes, so a
 * client that changed is picked up without a push.
 *
 * The `DNS_SERVER_SSO_*` variables can't do this: Technitium reads them only
 * when it has no config file yet (DnsServerCore/Auth/AuthManager.cs).
 *
 * A change restarts the web service on the nodes, not DNS. The server never
 * returns the client secret, so a secret edited by hand is not seen as drift.
 */

import * as pulumi from "@pulumi/pulumi";
import * as technitium from "@pulumi/technitium";
import { oidcBaoPath } from "components/bao.ts";
import type { GlobalResources } from "components/globals.ts";
import { TECHNITIUM_PRIMARY_CLUSTER } from "components/technitiumServe.ts";

export function configureTechnitiumLogin(globals: GlobalResources) {
  const parent = new pulumi.ComponentResource("custom:technitium:Login", "technitium-login", {});

  // Fails the run when the path is missing, on purpose. That happens only
  // between a primary move and the new primary's first stack run, and the
  // operator retries.
  const login = globals.store.getSecretByPath<{ client_id: string; client_secret: string; issuer: string }>(oidcBaoPath(TECHNITIUM_PRIMARY_CLUSTER, "technitium"));

  return new technitium.Sso(
    "sso",
    {
      enabled: true,
      authority: login.issuer,
      clientId: login.client_id,
      clientSecret: login.client_secret,
      // Only members of a mapped group may sign up. `scopes` is left out: the
      // server's default is the openid, profile, email this used to set.
      allowSignup: true,
      allowSignupOnlyForMappedUsers: true,
      groupMap: { admins: "Administrators" },
    },
    {
      parent,
      provider: globals.technitiumProvider,
      // Destroying it turns SSO off for the whole cluster.
      protect: true,
    },
  );
}
