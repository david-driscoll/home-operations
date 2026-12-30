/**
 * Turning a repository's Squad cast into the list of forge accounts it asks
 * for. Pure functions, no API calls: ./forgejo-bots.ts does the reading.
 *
 * The cast is `.squad/casting/registry.json`, which the `squad` CLI owns. It
 * says WHO is on a team. It deliberately cannot say what they may do: access
 * is written in ./forgejo-bots.ts, so merging to a source repository can add or
 * retire a member but never widen what one can reach.
 */

/** A bot account, as read from a source. */
export interface BotMember {
  login: string;
  displayName: string;
  role: string;
}

/** The parts of the registry this reads. */
interface CastRegistry {
  schema_version?: unknown;
  agents?: Record<string, { display_name?: unknown; role?: unknown; status?: unknown }>;
}

const REGISTRY_SCHEMA_VERSION = 1;

/** Lower case, starts with a letter, and short: these become logins, resource names and OpenBao paths. */
const LOGIN_PATTERN = /^[a-z][a-z0-9-]{0,38}[a-z0-9]$/;

/**
 * Logins a cast may never claim: people, and the accounts other files in this
 * stack own. Naming a member `renovate` must fail here, not fight over it.
 */
export const RESERVED_LOGINS: ReadonlySet<string> = new Set(["admin", "claude-code", "david", "estate-images", "flux", "forgejo-admin", "ghost", "github-mirror-sync", "renovate", "root"]);

/**
 * The active members of a cast, plus `extraMembers` the cast does not list
 * (Squad's built-in helpers), sorted by login.
 *
 * Throws on anything it does not recognise. The result IS the resource graph,
 * so treating a changed file format as an empty team would deactivate every
 * account in it.
 */
export function castMembers(source: string, registryJson: string, extraMembers: readonly BotMember[] = [], loginPrefix = ""): BotMember[] {
  let registry: CastRegistry;
  try {
    registry = JSON.parse(registryJson) as CastRegistry;
  } catch {
    throw new Error(`${source}: the Squad registry is not valid JSON`);
  }
  if (registry.schema_version !== REGISTRY_SCHEMA_VERSION) {
    throw new Error(`${source}: the Squad registry has schema_version ${String(registry.schema_version)}, and only ${REGISTRY_SCHEMA_VERSION} is understood`);
  }
  if (typeof registry.agents !== "object" || registry.agents === null) {
    throw new Error(`${source}: the Squad registry has no \`agents\``);
  }

  const members: BotMember[] = [];
  for (const [key, agent] of Object.entries(registry.agents)) {
    if (agent.status !== "active") continue;
    if (typeof agent.display_name !== "string" || typeof agent.role !== "string") {
      throw new Error(`${source}: Squad member \`${key}\` has no display_name or role`);
    }
    members.push({ login: key, displayName: agent.display_name, role: agent.role });
  }

  const prefixed = [...members, ...extraMembers].map(member => ({ ...member, login: `${loginPrefix}${member.login}` }));
  const seen = new Set<string>();
  for (const { login } of prefixed) {
    if (!LOGIN_PATTERN.test(login)) throw new Error(`${source}: \`${login}\` is not usable as a forge login`);
    if (RESERVED_LOGINS.has(login)) throw new Error(`${source}: \`${login}\` is a reserved login; rename the member or set a loginPrefix`);
    if (seen.has(login)) throw new Error(`${source}: \`${login}\` is listed twice`);
    seen.add(login);
  }
  return prefixed.sort((a, b) => a.login.localeCompare(b.login));
}

/** Two teams may both have a Neo; two accounts cannot share a login. */
export function assertUniqueLogins(teams: readonly { source: string; members: readonly BotMember[] }[]): void {
  const owners = new Map<string, string>();
  for (const { source, members } of teams) {
    for (const { login } of members) {
      const owner = owners.get(login);
      if (owner) throw new Error(`Bot login \`${login}\` is claimed by both ${owner} and ${source}; give one of them a loginPrefix`);
      owners.set(login, source);
    }
  }
}
