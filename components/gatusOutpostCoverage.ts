import type { ApplicationDefinitionSchema, GatusDefinition } from "@openapi/application-definition.js";

/**
 * Finds the Gatus checks that can only ever see the authentik outpost.
 *
 * Behind a `forward_single` proxy provider an unauthenticated request never
 * reaches the app: Traefik's forward-auth answers 302, Gatus follows it to the
 * authentik login page, and that page answers 200. A plain `[STATUS] == 200`
 * check therefore stays green while the app is down -- n8n crash-looped for a
 * whole day (2026-12-23) with its check green, and 26 hosts were in the same
 * state. A check gets past the outpost only through a path `skipPathRegex`
 * lets through (authentik tests a forward_single regex against the URL path
 * alone, no query string -- one regex per line).
 *
 * A check also counts as reaching the app when it carries a `[BODY]`
 * condition, which the login page cannot satisfy: if such a check is blocked it
 * goes red instead of lying. That covers carve-outs this code cannot see, such
 * as a separate HTTPRoute rule with no outpost on it (lazylibrarian's `/api`).
 *
 * Only an app with NO check that reaches it is reported. One outpost-level
 * check beside a real one (homelab-diagram's SPA shell plus its /api/ping) is a
 * deliberate pairing, not a mistake.
 *
 * The definition cannot say whether the route really applies the outpost:
 * several forward_single apps (bazarr, qbittorrent, ...) route through
 * `local-user`, which has no outpost, so their plain checks do reach the app.
 * Those are reported too -- a [BODY] condition is what settles them.
 *
 * Kept import-free (the type import is erased) so tests load it without
 * authentik.ts and its module graph.
 */
export interface OutpostOnlyChecks {
  /** The provider's external host, e.g. `n8n.example.com`. */
  host: string;
  /** Paths of the checks that stop at the outpost, in definition order. */
  paths: string[];
}

/** One RegExp per non-empty line of an authentik `skipPathRegex`; a line that is not a valid JS regex is dropped. */
export function skipPathPatterns(skipPathRegex: string | undefined): RegExp[] {
  return (skipPathRegex ?? "")
    .split("\n")
    .map(line => line.trim())
    .filter(line => line.length > 0)
    .flatMap(line => {
      try {
        return [new RegExp(line)];
      } catch {
        return [];
      }
    });
}

function parseHttpUrl(value: string | undefined): URL | undefined {
  if (!value || !/^https?:\/\//i.test(value)) return undefined;
  try {
    return new URL(value);
  } catch {
    return undefined;
  }
}

/** True when the check either asserts on the body or targets a path the outpost lets through. */
export function checkReachesApp(endpoint: GatusDefinition, patterns: readonly RegExp[]): boolean {
  if (endpoint.conditions?.some(condition => condition.includes("[BODY]"))) return true;
  const url = parseHttpUrl(endpoint.url);
  return url !== undefined && patterns.some(pattern => pattern.test(url.pathname));
}

/**
 * The checks of a forward_single application that all stop at the outpost, or
 * undefined when the app is not forward_single, has no check on its external
 * host, or at least one of those checks reaches the app.
 */
export function outpostOnlyGatusChecks(definition: ApplicationDefinitionSchema, endpoints: readonly GatusDefinition[]): OutpostOnlyChecks | undefined {
  const proxy = definition.spec.authentik?.proxy;
  if (proxy?.mode !== "forward_single") return undefined;
  const external = parseHttpUrl(proxy.externalHost);
  if (!external) return undefined;

  const host = external.host.toLowerCase();
  const patterns = skipPathPatterns(proxy.skipPathRegex);
  const onHost = endpoints.filter(endpoint => parseHttpUrl(endpoint.url)?.host.toLowerCase() === host);
  if (onHost.length === 0 || onHost.some(endpoint => checkReachesApp(endpoint, patterns))) return undefined;

  return { host, paths: onHost.map(endpoint => parseHttpUrl(endpoint.url)?.pathname ?? "/") };
}
