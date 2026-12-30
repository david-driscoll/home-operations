/**
 * Forge accounts for the AI team members of any number of repositories.
 *
 * A source is a repository on the forge with a Squad in it. Its members come
 * from the file the `squad` CLI already keeps, `.squad/casting/registry.json`,
 * and their pictures from `.squad/avatars/<member>.png`. Every active member
 * gets:
 *   - an account (createUser in ./forgejo-renovate.ts) and its avatar;
 *   - its own personal access token, with the source's scopes;
 *   - a collaborator grant on each of the source's repositories, and since the
 *     account is `restricted`, sight of nothing else;
 *   - `username` and `token` in OpenBao at
 *     `clusters/equestria/apps/forgejo/bot-tokens/<login>`. The paseo pod may
 *     log in to OpenBao and read exactly those ({@link PASEO_TOKEN_READER},
 *     used by scripts/fj-as). The password is at `forgejo/bots/<login>`, a
 *     path of its own because a policy cannot hide one field of a secret.
 *
 * To give another repository's Squad accounts, add it to {@link BOT_SOURCES}.
 *
 * ## The repository says who, this file says what
 *
 * Agents can merge to these repositories. If a file there could name scopes or
 * target repositories, a merge could hand a bot more access than anyone here
 * agreed to. So access lives only in this file, and the most a merge can do is
 * add a member with exactly the access its team already has.
 *
 * ## Why the lists are resolved before the graph is built
 *
 * Same reason as discoverForgejoTargets in ./forgejo-renovate.ts: resources
 * made inside an `.apply()` are invisible to `pulumi preview`. A source that
 * cannot be read fails the run rather than resolving to an empty team, which
 * would deactivate its accounts.
 */

import { getBlob, repoGetContents } from "@llamaduck/forgejo-ts";
import type { Client } from "@llamaduck/forgejo-ts/client";
import * as forgejo from "@pulumi/forgejo";
import * as pulumi from "@pulumi/pulumi";
import { ComponentResource, type ComponentResourceOptions } from "@pulumi/pulumi";
import * as vault from "@pulumi/vault";
import { baoKvSecret, baoProvenance } from "components/bao.ts";
import type { GlobalResources } from "components/globals.ts";
import { type ForgejoLabel, ForgejoLabels } from "dynamic/forgejo/ForgejoLabels.ts";
import { ForgejoUserAvatar } from "dynamic/forgejo/ForgejoUserAvatar.ts";
import { ForgejoRequestError } from "./forgejo-admin-client.ts";
import { assertUniqueLogins, type BotMember, castMembers } from "./forgejo-bots-cast.ts";
import { type ForgejoConfigurationComponent, forgejoAdminClient, GITHUB_MIRROR_ORG, type TOKEN_SCOPES } from "./forgejo-renovate.ts";

interface RepositoryRef {
  owner: string;
  name: string;
}

interface BotSource {
  /** Where the cast and avatars are read from, on the forge, at `ref`. */
  repository: RepositoryRef;
  ref: string;
  /** Members the cast does not list. Squad keeps its built-in helpers out of it. */
  extraMembers: readonly BotMember[];
  /** Put in front of every login, for a team whose names another team already uses. */
  loginPrefix?: string;
  /**
   * Only the `write:` half of a pair, never both: Forgejo stores just that one,
   * and the difference would mint a new token on every run.
   */
  scopes: readonly TOKEN_SCOPES[];
  /** The only repositories these accounts can see. */
  grants: readonly (RepositoryRef & { permission: "read" | "write" })[];
}

/**
 * Where the home-operations Squad's issues live. Private, unlike the GitHub
 * repository its pull requests go to.
 */
const SQUAD_REPOSITORY: RepositoryRef = { owner: "home-operations", name: "squad" };

const BOT_SOURCES: readonly BotSource[] = [
  {
    // The forge's copy of this repository (./forgejo-github-mirror.ts).
    repository: { owner: GITHUB_MIRROR_ORG, name: "home-operations" },
    ref: "main",
    extraMembers: [{ login: "ralph", displayName: "Ralph", role: "Work Monitor" }],
    // Issues are the job. The rest is what the API needs to look up the
    // repository and the caller.
    scopes: ["write:issue", "read:repository", "read:user"],
    // `write`, because labelling and assigning an issue takes it.
    grants: [{ ...SQUAD_REPOSITORY, permission: "write" }],
  },
];

/** The labels .squad/routing.md gives a meaning to, before the one per member. */
const SQUAD_LABELS: readonly ForgejoLabel[] = [
  { name: "squad", color: "5319e7", description: "Needs triage by Morpheus" },
  { name: "ready", color: "0e8a16", description: "Released for building. Added by David only" },
  { name: "in-progress", color: "1d76db", description: "An agent is working on it" },
  { name: "waiting", color: "d93f0b", description: "Waiting for an answer from David" },
];
const MEMBER_LABEL_COLOR = "bfd4f2";

/** OpenBao directory of the bots' tokens, one item per login, under the `secrets` mount. */
const BOT_TOKENS_PATH = "clusters/equestria/apps/forgejo/bot-tokens";

/**
 * The OpenBao policy, and the `kubernetes` auth role granting it, that let the
 * paseo pod's own ServiceAccount read the bots' tokens and nothing else.
 *
 * Creating them takes grants on the `pulumi` policy, by these names:
 * bootstrap/openbao/equestria-init.sh, applied with `mise run bao:policies`.
 */
const PASEO_TOKEN_READER = "paseo-forgejo-bot-tokens";

/** A source with everything that had to be read from the forge. */
interface BotTeam {
  source: BotSource;
  members: readonly BotMember[];
  /** Login to git blob sha, for the members that have a picture. */
  avatars: ReadonlyMap<string, string>;
}

const fullName = (repository: RepositoryRef): string => `${repository.owner}/${repository.name}`;

/** The entries of a directory, or null when it does not exist. */
async function listDirectory(client: Client, source: BotSource, filepath: string): Promise<{ name: string; sha: string }[] | null> {
  try {
    const response = await repoGetContents({ client, path: { owner: source.repository.owner, repo: source.repository.name, filepath }, query: { ref: source.ref }, throwOnError: true });
    // A directory answers with a list, which the generated type does not know.
    const entries: unknown = response.data;
    if (!Array.isArray(entries)) throw new Error(`${fullName(source.repository)}: ${filepath} is not a directory`);
    return (entries as { name?: string; sha?: string }[]).flatMap(entry => (entry.name && entry.sha ? [{ name: entry.name, sha: entry.sha }] : []));
  } catch (error) {
    if (error instanceof ForgejoRequestError && error.status === 404) return null;
    throw error;
  }
}

async function readTeam(client: Client, source: BotSource): Promise<BotTeam> {
  const name = fullName(source.repository);
  const registry = (await listDirectory(client, source, ".squad/casting"))?.find(entry => entry.name === "registry.json");
  if (!registry) throw new Error(`${name} has no .squad/casting/registry.json on ${source.ref}; remove it from BOT_SOURCES if its Squad is gone`);
  const blob = await getBlob({ client, path: { owner: source.repository.owner, repo: source.repository.name, sha: registry.sha }, throwOnError: true });
  const members = castMembers(name, Buffer.from(blob.data?.content ?? "", "base64").toString("utf8"), source.extraMembers, source.loginPrefix);

  const pictures = new Map((await listDirectory(client, source, ".squad/avatars"))?.map(entry => [entry.name, entry.sha]));
  const avatars = new Map<string, string>();
  for (const { login } of members) {
    const sha = pictures.get(`${login.slice(source.loginPrefix?.length ?? 0)}.png`);
    if (sha) avatars.set(login, sha);
    // Not an error: the account works without one, and the next run adds it
    // once the file has reached the forge.
    else pulumi.log.warn(`${name} has no .squad/avatars picture for ${login} on ${source.ref}; its account gets the default one for now.`);
  }
  return { source, members, avatars };
}

export interface ForgejoBotsArgs {
  globals: GlobalResources;
  forgejo: ForgejoConfigurationComponent;
}

export async function configureForgejoBots(args: ForgejoBotsArgs): Promise<ForgejoBotsComponent> {
  const client = await forgejoAdminClient(args.globals);
  const teams = await Promise.all(BOT_SOURCES.map(source => readTeam(client, source)));
  assertUniqueLogins(teams.map(team => ({ source: fullName(team.source.repository), members: team.members })));
  return new ForgejoBotsComponent({ ...args, teams });
}

export class ForgejoBotsComponent extends ComponentResource {
  constructor(args: ForgejoBotsArgs & { teams: readonly BotTeam[] }, opts?: ComponentResourceOptions) {
    super("custom:forgejo:bots", "forgejo-bots", {}, opts);
    const { globals } = args;
    const provider = args.forgejo.forgejoProvider;
    const admin = vault.kv.getSecretV2Output({ mount: "secrets", name: "clusters/equestria/apps/forgejo/credentials" }, { provider: globals.baoProvider });
    const connection = {
      baseUrl: pulumi.interpolate`https://git.${globals.searchDomain}`,
      adminUsername: admin.data.apply(data => data.username),
      adminPassword: admin.data.apply(data => pulumi.secret(data.password)),
    };

    const squadRepository = new forgejo.Repository(
      "forgejo-bots-repository-squad",
      {
        ...SQUAD_REPOSITORY,
        description: "The Squad's issues: what the agents are asked to do, and their questions. No code. Managed by stacks/system.",
        private: true,
        // Left empty on purpose: issues do not need a commit, and Renovate
        // skips an empty repository instead of opening an onboarding request.
        autoInit: false,
        defaultBranch: "main",
        hasActions: false,
        hasIssues: true,
        hasPullRequests: false,
        hasPackages: false,
        hasProjects: true,
        hasReleases: false,
        hasWiki: false,
      },
      // Its issues exist nowhere else.
      { provider, parent: this, protect: true },
    );

    const repositoryIds = new Map<string, pulumi.Input<number>>([[fullName(SQUAD_REPOSITORY), squadRepository.repositoryId]]);
    const repositoryId = (repository: RepositoryRef): pulumi.Input<number> => {
      const key = fullName(repository);
      const known = repositoryIds.get(key);
      if (known !== undefined) return known;
      const id = forgejo.getRepositoryOutput({ owner: repository.owner, name: repository.name }, { provider, parent: this }).id;
      repositoryIds.set(key, id);
      return id;
    };

    for (const { source, members, avatars } of args.teams) {
      for (const member of members) {
        const bot = args.forgejo.createUser(
          {
            fullName: `${member.displayName} (Squad)`,
            login: member.login,
            description: `${member.role}, an AI agent on ${source.repository.name}. Managed by stacks/system.`,
            active: true,
            admin: false,
            mustChangePassword: false,
            visibility: "limited",
            deactivateOnDestroy: true,
            location: "Equestria",
            // Forgejo applies this flag to token authentication too.
            prohibitLogin: false,
            allowGitHook: false,
            maxRepoCreation: 0,
            restricted: true,
          },
          [...source.scopes],
          globals,
          provider,
          { resourcePrefix: `forgejo-bot-${member.login}`, tokenName: "Squad agent", versionTokenName: true },
        );

        for (const grant of source.grants) {
          new forgejo.Collaborator(`forgejo-bot-${member.login}-${grant.owner}-${grant.name}`, { repositoryId: repositoryId(grant), user: bot.user.login, permission: grant.permission }, { provider, parent: bot.user });
        }

        const blobSha = avatars.get(member.login);
        if (blobSha) {
          new ForgejoUserAvatar(
            `forgejo-bot-${member.login}-avatar`,
            {
              ...connection,
              login: bot.user.login,
              password: bot.password.result,
              sourceOwner: source.repository.owner,
              sourceRepository: source.repository.name,
              blobSha,
            },
            { parent: bot.user },
          );
        }

        baoKvSecret(
          `forgejo-bot-${member.login}-token-secret`,
          {
            mount: "secrets",
            path: `${BOT_TOKENS_PATH}/${member.login}`,
            data: { username: bot.user.login, token: bot.token.token },
            concealedFields: ["token"],
            customMetadata: baoProvenance({
              source_title: `Forgejo bot ${member.displayName} (token)`,
              source_tags: "forgejo,agents,squad",
            }),
          },
          { provider: globals.baoProvider, parent: this },
        );

        // A person's way back in. Nothing reads it.
        baoKvSecret(
          `forgejo-bot-${member.login}-credentials`,
          {
            mount: "secrets",
            path: `clusters/equestria/apps/forgejo/bots/${member.login}`,
            data: { username: bot.user.login, password: bot.password.result },
            concealedFields: ["password"],
            customMetadata: baoProvenance({
              source_title: `Forgejo bot ${member.displayName}`,
              source_tags: "forgejo,agents,squad",
            }),
          },
          { provider: globals.baoProvider, parent: this },
        );
      }
    }

    const tokenPolicy = new vault.Policy(
      PASEO_TOKEN_READER,
      {
        name: PASEO_TOKEN_READER,
        policy: `# The paseo pod reading the Squad's forge tokens. Managed by stacks/system/forgejo-bots.ts.
path "secrets/data/${BOT_TOKENS_PATH}/*" {
  capabilities = ["read"]
}
`,
      },
      { provider: globals.baoProvider, parent: this },
    );
    new vault.kubernetes.AuthBackendRole(
      PASEO_TOKEN_READER,
      {
        backend: "kubernetes",
        roleName: PASEO_TOKEN_READER,
        boundServiceAccountNames: ["paseo"],
        boundServiceAccountNamespaces: ["agents"],
        tokenPolicies: [tokenPolicy.name],
        // Long enough to log in and read one item.
        tokenTtl: 60,
        tokenMaxTtl: 60,
      },
      { provider: globals.baoProvider, parent: this },
    );

    // One label per member that can be handed an issue. Ralph hands them out.
    const team = args.teams.find(({ source }) => source.grants.some(grant => fullName(grant) === fullName(SQUAD_REPOSITORY)));
    const helpers = new Set(team?.source.extraMembers.map(member => member.login));
    new ForgejoLabels(
      "forgejo-bots-repository-squad-labels",
      {
        ...connection,
        owner: squadRepository.owner.apply(owner => owner ?? SQUAD_REPOSITORY.owner),
        repository: squadRepository.name,
        labels: [
          ...SQUAD_LABELS,
          ...(team?.members ?? []).filter(member => !helpers.has(member.login)).map(member => ({ name: `squad:${member.login}`, color: MEMBER_LABEL_COLOR, description: `${member.displayName}: ${member.role}` })),
        ],
      },
      { parent: squadRepository },
    );
  }
}
