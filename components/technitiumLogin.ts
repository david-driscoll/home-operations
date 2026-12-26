/**
 * All Technitium nodes share one login. The cluster syncs its SSO settings from
 * the primary, so every node presents the same authentik client, whichever node
 * is primary. One host therefore owns the authentik provider, and the others
 * create none (docker/_common/technitium/definition.yaml lists every node's
 * login address).
 *
 * The owner is Celestia because the live cluster already presents its client.
 * It has nothing to do with which node is primary, so a primary move doesn't
 * touch it. Changing it changes the client, and the SSO settings on the primary
 * would have to be edited to match.
 */
import type { ApplicationDefinitionSchema } from "@openapi/application-definition.js";

export const TECHNITIUM_LOGIN_CLUSTER = "celestia";

/**
 * The definition, minus its login on every Dockge host but the owner. Those
 * keep their Library entry, admins-only access and Gatus checks.
 */
export function withSharedTechnitiumLogin(clusterKey: string, definition: ApplicationDefinitionSchema): ApplicationDefinitionSchema {
  if (definition.metadata.name !== "technitium" || clusterKey === TECHNITIUM_LOGIN_CLUSTER) return definition;
  const { authentik: _sharedLogin, ...spec } = definition.spec;
  return { ...definition, spec };
}
