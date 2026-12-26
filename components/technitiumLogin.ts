/**
 * All Technitium nodes share one login. The cluster syncs its SSO settings from
 * the primary, so every node presents the same authentik client. The primary's
 * host owns that client, and the other Dockge hosts create none
 * (docker/_common/technitium/definition.yaml lists every node's login address).
 *
 * The owner follows TECHNITIUM_PRIMARY_CLUSTER. When that changes, the new
 * owner gets a login, the old one's is deleted, and
 * stacks/unifi-network/technitium-login.ts points the cluster at the new one.
 * Logins fail until both stacks have run.
 */
import type { ApplicationDefinitionSchema } from "@openapi/application-definition.js";
import { TECHNITIUM_PRIMARY_CLUSTER } from "./technitiumServe.ts";

/**
 * The definition, minus its login on every Dockge host but the primary. Those
 * keep their Library entry, admins-only access and Gatus checks.
 */
export function withSharedTechnitiumLogin(clusterKey: string, definition: ApplicationDefinitionSchema): ApplicationDefinitionSchema {
  if (definition.metadata.name !== "technitium" || clusterKey === TECHNITIUM_PRIMARY_CLUSTER) return definition;
  const { authentik: _sharedLogin, ...spec } = definition.spec;
  return { ...definition, spec };
}
