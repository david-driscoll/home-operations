// ghcr release dates for Renovate: one image's tags, each with the day it was
// pushed and its digest.
//
// Renovate's `docker` datasource reads a release date from Docker Hub only.
// For ghcr.io it returns none, so `minimumReleaseAge` has nothing to count and
// (with `timestamp-optional`) lets the update straight through. GitHub does
// have the answer, in the Packages API rather than in the registry: every
// pushed image is a "package version" carrying its tags, its digest and
// `created_at`.
//
//   GET /ghcr/<owner>/<image>   ->   {"releases": [{version, releaseTimestamp,
//                                     digest}, ...], "sourceUrl": "..."}
//
// which is the shape Renovate's custom datasource wants as it stands -- no
// transform on its side. `customDatasources.ghcr` in .github/renovate.json5
// points here, and the digest is what lets a `tag@sha256:...` pin keep its
// digest through a datasource that is not `docker`.
//
// Why a service and not the API called from Renovate directly: a custom
// datasource reads ONE page. The API answers newest first, 100 a page, and a
// repository that pushes a tag per commit (`sha-...`, `cache-...`) buries a
// week-old release several pages down. This pages, and throws the noise away.
//
// ONE DEPENDENCY, AND NO BUILD: GitHub is called through Octokit
// (`@octokit/rest`), which Bun fetches from npm the first time the import is
// reached -- there is no node_modules beside this file, and with none Bun
// installs on demand into its cache (BUN_INSTALL_CACHE_DIR, under the pod's
// writable /tmp). The version is pinned by OCTOKIT_VERSION in
// ../helmrelease.yaml, where Renovate can see it. Its own dependencies are
// NOT pinned: there is no lockfile, so they are whatever is current when the
// pod starts.
//
// Loaded on the first lookup, not at start, and tried again after a failure:
// the relay's own job (POST /flux in server.mjs) must not depend on npm
// being reachable.

const PER_PAGE = 100;
// How far back to read: until pushes older than MAX_AGE_DAYS, or MAX_PAGES
// pages, whichever comes first. A quiet image is one or two pages. A busy one
// is deep: on 2026-10-13 immich-server's newest 2000 pushes reached back
// eleven days, five version tags among them.
//
// Renovate gets every version NEWER than the pin either way. What the pin
// itself being in the list buys is quiet: without it Renovate still offers
// the update but warns "Could not determine new digest", because it also
// asks what the PINNED tag's digest is now. A year, because at 90 days one of
// the 84 pins was outside (netbootxyz) and at 365 none was.
const MAX_AGE_MS = Number(process.env.GHCR_MAX_AGE_DAYS ?? 365) * 86_400_000;
const MAX_PAGES = Number(process.env.GHCR_MAX_PAGES ?? 50);
const WAVE = 10;

// When MAX_PAGES runs out first, the registry fills in the rest. On
// 2026-12-15 fifty pages reached back sixteen days for navidrome and
// twenty-five for immich-server (`develop`, `pr-*` and `commit-*` pushes, each
// with its per-platform manifests), so neither pin was in the list and
// Renovate warned "Could not determine new digest" on every run. No page
// count fixes that: a year of navidrome is over a thousand pages an hour.
//
// The registry's own tag list is complete. It is anonymous, so it costs
// nothing from the GitHub token's budget (immich-server, 35,000 tags: 36
// pages, eight seconds). The newest REGISTRY_TAGS version tags the paging did
// not reach are added with the digest the registry serves for them and NO
// releaseTimestamp. That is honest: all GitHub says is that they were pushed
// before the oldest version paged, which is already older than any wait
// `minimumReleaseAge` asks for.
const REGISTRY = process.env.GHCR_REGISTRY_URL ?? "https://ghcr.io";
const REGISTRY_TAGS = Number(process.env.GHCR_REGISTRY_TAGS ?? 40);
const REGISTRY_TAG_PAGES = 100;
const MANIFEST_TYPES = [
  "application/vnd.oci.image.index.v1+json",
  "application/vnd.docker.distribution.manifest.list.v2+json",
  "application/vnd.oci.image.manifest.v1+json",
  "application/vnd.docker.distribution.manifest.v2+json",
].join(", ");
// GitHub calls in flight at once, across ALL lookups. Renovate asks about many
// images at the same moment at the start of a run, and each lookup asks for
// ten pages, so without a cap one run start is hundreds of calls at once.
//
// Sixteen: thirty lookups at once took 56 seconds at eight in flight. Each
// waits its turn, and Renovate gives up on a request after 60 seconds by
// default (raised for this host in ../renovate/renovatejob.yaml).
const MAX_IN_FLIGHT = Number(process.env.GHCR_MAX_IN_FLIGHT ?? 16);
let inFlight = 0;
const waiting = [];
async function limited(call) {
  if (inFlight >= MAX_IN_FLIGHT) await new Promise(resolve => waiting.push(resolve));
  inFlight++;
  try {
    return await call();
  } finally {
    inFlight--;
    waiting.shift()?.();
  }
}

// GitHub refuses SOME of these calls, now and then, with
//
//   403 Resource not accessible by integration
//
// -- a permission answer, for packages it serves to the same token the rest
// of the time. Seen in the cluster on 2026-10-14: thirteen refusals for
// eleven images inside 25 seconds of one Renovate run start, while the other
// lookups in that burst succeeded with the same token; an hour later, sixty
// calls in a row for three of those images all answered 200. The cause is
// GitHub's and unknown here. So a 403 or 429 is tried once more after
// GitHub's own `retry-after`, or twenty seconds; a 404 is final.
async function withRetry(call) {
  try {
    return await limited(call);
  } catch (error) {
    if (error?.status !== 403 && error?.status !== 429) throw error;
    const seconds = Math.min(Number(error?.response?.headers?.["retry-after"]) || 20, 60);
    await new Promise(resolve => setTimeout(resolve, seconds * 1000));
    return await limited(call);
  }
}
// Renovate asks once per dependency per run, the same image is often pinned
// in several files, and runs come more than once an hour. An hour, because the
// token's budget is shared with Renovate itself: measured on 2026-10-13, one
// uncached pass over the 84 images this estate pins cost 1,874 API calls of
// the 12,500 an hour the token has. A date that is an hour late does not
// matter to a wait counted in days.
const CACHE_MS = Number(process.env.GHCR_CACHE_SECONDS ?? 3600) * 1000;

// A tag that names a version: `1.2.3`, `v1.2`, `2026.10.1-alpine`, `5`.
// Not a commit (`sha-...`, or bare hex with no dot), a build cache, a branch
// or `latest`/`stable` -- those move, and Renovate follows them by digest
// through the `docker` datasource as before.
const VERSION_TAG = /^v?\d+(\.\d+)*([-+.][0-9A-Za-z][0-9A-Za-z.+-]*)?$/;
const BARE_HEX = /^[0-9a-f]{7,64}$/;
const isVersionTag = tag => VERSION_TAG.test(tag) && !(BARE_HEX.test(tag) && !/^\d{1,6}$/.test(tag));

// GitHub's names: an owner is letters, digits and hyphens; an image is path
// segments of lowercase letters, digits, `.`, `_` and `-`.
const OWNER = /^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$/;
const IMAGE = /^[a-z0-9]+(?:[._-][a-z0-9]+)*(?:\/[a-z0-9]+(?:[._-][a-z0-9]+)*)*$/;

const cache = new Map();

const json = (body, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

let loading;
function loadOctokit() {
  loading ??= import(`@octokit/rest@${process.env.OCTOKIT_VERSION ?? "22.0.1"}`).then(
    module => module.Octokit,
    error => {
      loading = undefined;
      throw error;
    },
  );
  return loading;
}

async function lookup(owner, image, token) {
  const Octokit = await loadOctokit();
  // A client per lookup: the token is an hourly one.
  // Its logger is silenced: Octokit prints a line of its own for every
  // refused request, ten at a time here, and the one JSON line this file
  // logs per lookup says the same thing.
  const quiet = () => {};
  // GITHUB_API_URL is for tests against a fake GitHub; unset, it is GitHub.
  const octokit = new Octokit({
    auth: token,
    userAgent: "forgejo-github-sync",
    log: { debug: quiet, info: quiet, warn: quiet, error: quiet },
    ...(process.env.GITHUB_API_URL ? { baseUrl: process.env.GITHUB_API_URL } : {}),
  });
  // The `...ForUser` routes answer for organizations too. Octokit encodes the
  // `/` in an image name such as `owner/app/server`.
  const pkg = { package_type: "container", package_name: image, username: owner };
  const request = () => ({ signal: AbortSignal.timeout(20_000) });

  const releases = [];
  const seen = new Set();
  let pages = 0;
  let reachedEnd = false;
  const cutoff = Date.now() - MAX_AGE_MS;
  // Octokit's own paginator reads one page after another, and twenty pages in
  // a row took twelve seconds with the caller waiting. So the pages are asked
  // for by number, a wave at a time.
  waves: for (let first = 1; first <= MAX_PAGES; first += WAVE) {
    const numbers = Array.from({ length: Math.min(WAVE, MAX_PAGES - first + 1) }, (_, i) => first + i);
    const answers = await Promise.all(
      numbers.map(page => withRetry(() => octokit.rest.packages.getAllPackageVersionsForPackageOwnedByUser({ ...pkg, per_page: PER_PAGE, page, request: request() }))),
    );
    for (const { data: body } of answers) {
      pages++;
      for (const version of body) {
        for (const tag of version.metadata?.container?.tags ?? []) {
          // Newest first, so the first sight of a tag is where it points now.
          if (seen.has(tag) || !isVersionTag(tag)) continue;
          seen.add(tag);
          releases.push({ version: tag, releaseTimestamp: version.created_at, digest: version.name });
        }
      }
      const oldest = body[body.length - 1]?.created_at;
      if (body.length < PER_PAGE || (oldest && Date.parse(oldest) < cutoff)) {
        reachedEnd = true;
        break waves;
      }
    }
  }
  let fromRegistry = 0;
  if (!reachedEnd) {
    // Never fail the lookup over the fallback: what the pages found stands.
    const older = await registryReleases(`${owner}/${image}`, seen).catch(() => []);
    releases.push(...older);
    fromRegistry = older.length;
  }
  // The repository the image is built from, for the changelog in the pull
  // request -- what the `docker` datasource would have read from a label.
  // Not worth failing the lookup over.
  const sourceUrl = await withRetry(() => octokit.rest.packages.getPackageForUser({ ...pkg, request: request() })).then(
    ({ data }) => data.repository?.html_url,
    () => undefined,
  );
  return { pages, fromRegistry, result: { releases, ...(sourceUrl ? { sourceUrl } : {}) } };
}

// Highest version first; `v` ignored, numbers compared as numbers.
const byVersionDesc = (a, b) => b.replace(/^v/, "").localeCompare(a.replace(/^v/, ""), "en", { numeric: true });

// The newest REGISTRY_TAGS version tags not in `seen`, each with its digest,
// read from the registry anonymously (public images only; a private one fails
// at the token and the caller keeps what it had).
async function registryReleases(name, seen) {
  const signal = () => AbortSignal.timeout(20_000);
  const auth = await fetch(`${REGISTRY}/token?scope=repository:${name}:pull`, { signal: signal() });
  if (!auth.ok) throw new Error(`registry token: ${auth.status}`);
  const headers = { Authorization: `Bearer ${(await auth.json()).token}` };

  // Paged by `Link: <...>; rel="next"`, a path on the same host.
  const tags = new Set();
  let next = `/v2/${name}/tags/list?n=1000`;
  for (let page = 0; next && page < REGISTRY_TAG_PAGES; page++) {
    const response = await fetch(`${REGISTRY}${next}`, { headers, signal: signal() });
    if (!response.ok) throw new Error(`registry tags: ${response.status}`);
    for (const tag of (await response.json()).tags ?? []) if (isVersionTag(tag) && !seen.has(tag)) tags.add(tag);
    next = /<([^>]+)>;\s*rel="next"/.exec(response.headers.get("link") ?? "")?.[1];
  }

  const wanted = [...tags].sort(byVersionDesc).slice(0, REGISTRY_TAGS);
  const releases = [];
  for (let i = 0; i < wanted.length; i += WAVE) {
    const digests = await Promise.all(
      wanted.slice(i, i + WAVE).map(tag =>
        fetch(`${REGISTRY}/v2/${name}/manifests/${encodeURIComponent(tag)}`, {
          method: "HEAD",
          headers: { ...headers, Accept: MANIFEST_TYPES },
          signal: signal(),
        }).then(
          response => (response.ok ? response.headers.get("docker-content-digest") : null),
          () => null,
        ),
      ),
    );
    digests.forEach((digest, j) => digest && releases.push({ version: wanted[i + j], digest }));
  }
  return releases;
}

// `path` is what follows `/ghcr/`. `readToken` is called per lookup: the
// token is an hourly GitHub App one, re-read from its mounted file each time.
export async function ghcr(path, readToken, log = () => {}) {
  const slash = path.indexOf("/");
  const owner = slash > 0 ? path.slice(0, slash) : "";
  const image = slash > 0 ? path.slice(slash + 1) : "";
  if (!OWNER.test(owner) || !IMAGE.test(image)) return json({ error: "expected /ghcr/<owner>/<image>" }, 400);

  const key = `${owner}/${image}`;
  const hit = cache.get(key);
  if (hit && Date.now() - hit.at < CACHE_MS) return json(hit.result);

  let found;
  try {
    found = await lookup(owner, image, await readToken());
  } catch (error) {
    // Octokit throws on anything but 2xx, with the HTTP status on the error.
    // 404: no such image, or it is private to someone else. 401/403: the
    // token. Either way Renovate is told the lookup failed, so it reports
    // that for this one dependency rather than "no updates". No status at
    // all is GitHub, or npm on the first lookup, being unreachable.
    const status = typeof error?.status === "number" ? error.status : undefined;
    // GitHub's own message is kept: a 403 can be access or rate, and only the
    // message says which.
    log(status ? "ghcr lookup refused" : "ghcr lookup failed", { package: key, ...(status ? { status } : {}), error: String(error?.message ?? error).slice(0, 200) });
    // The last good answer for this image, however old, beats a failed
    // lookup: what it lists is still true, it only lacks anything pushed
    // since. Not for a 404 -- the package is gone. Lost when the pod restarts.
    if (hit && status !== 404) {
      log("ghcr served stale", { package: key, age_seconds: Math.round((Date.now() - hit.at) / 1000) });
      return json(hit.result);
    }
    return json({ error: status ? `github answered ${status}` : "lookup failed" }, status === 404 ? 404 : 502);
  }
  cache.set(key, { at: Date.now(), result: found.result });
  log("ghcr lookup", { package: key, pages: found.pages, releases: found.result.releases.length, ...(found.fromRegistry ? { from_registry: found.fromRegistry } : {}) });
  return json(found.result);
}
