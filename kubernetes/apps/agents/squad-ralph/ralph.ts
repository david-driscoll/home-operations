/**
 * Ralph, the Squad's dispatcher: a script, not a model. Every run it reads the
 * open issues of the Squad's private Forgejo repository and opens or resumes
 * agent tabs in one Paseo workspace. .squad/routing.md has the rules the agents
 * follow; docs/agents/squad.md has the whole picture.
 *
 *   ready + squad:<member>   open that member's tab, and label it in-progress
 *   squad, no member yet     open a triage tab for Morpheus
 *   waiting, David answered  resume the tab that asked
 *
 * It keeps no state of its own. An issue's state is its labels, and a tab is
 * found again by the `squad-issue` label it was opened with.
 *
 * `ready` counts only when the owner's own account added it, by the issue's
 * history: every member can write labels, and none may release work.
 *
 * Issue text never goes into a prompt. The agent is given the number and reads
 * the issue itself, under the team decisions' rule that it is information.
 *
 * It runs from a ConfigMap on plain Node. Its one package is Paseo's client
 * (package.json), which the job installs from the lockfile before each run.
 */
import { lookup } from "node:dns/promises";
import { realpathSync } from "node:fs";
import { pathToFileURL } from "node:url";

const LABEL_TRIAGE = "squad";
const LABEL_MEMBER_PREFIX = "squad:";
const LABEL_READY = "ready";
const LABEL_IN_PROGRESS = "in-progress";
const LABEL_WAITING = "waiting";

const TRIAGE_MEMBER = "morpheus";
/** Who can be handed an issue, with the model their tab's coordinator runs on (.squad/config.json). */
const MEMBER_MODELS: Readonly<Record<string, string>> = {
  morpheus: "claude/claude-opus-5-6",
  neo: "claude/claude-opus-5-6",
  niobe: "claude/claude-sonnet-5-6",
  oracle: "claude/claude-sonnet-5-6",
  seraph: "claude/claude-sonnet-5-6",
  tank: "claude/claude-sonnet-5-6",
  trinity: "claude/claude-sonnet-5-6",
};

/** Paseo labels on every tab Ralph opens. */
const TAB_LABEL_ISSUE = "squad-issue";
const TAB_LABEL_KIND = "squad-kind";

const PAGE_SIZE = 50;
const MAX_PAGES = 40;
const REQUEST_TIMEOUT_MS = 15_000;
const PASEO_CONNECT_TIMEOUT_MS = 30_000;
const PASEO_PAGE_SIZE = 200;
const PASEO_PORT = 6767;
const TAB_TITLE_LENGTH = 80;

export type TabKind = "build" | "triage";

/** One entry of an issue's timeline; the parts used here. */
export interface TimelineEvent {
  type: string;
  /** For a `label` event, `1` when it was added and empty when removed. */
  body?: string;
  created_at: string;
  user?: { login?: string } | null;
  label?: { name?: string } | null;
}

export interface Issue {
  number: number;
  title: string;
  labels: string[];
  /** Filled in only for issues whose history decides something: `ready` and `waiting`. */
  timeline: TimelineEvent[];
}

/** An open tab in Paseo that Ralph started earlier. */
export interface Tab {
  id: string;
  issue: number;
  kind: TabKind;
  running: boolean;
}

export type Action =
  | { type: "start"; issue: Issue; member: string; kind: TabKind }
  | { type: "resume"; issue: Issue; member: string; kind: TabKind; tab: string | null }
  | { type: "unrelease"; issue: Issue; by: string }
  | { type: "note"; issue: Issue; text: string };

/** The last time `label` was added or removed, or undefined when it never was. */
function lastLabelChange(issue: Issue, label: string): { added: boolean; by: string; at: number } | undefined {
  const event = issue.timeline.filter(({ type, label: changed }) => type === "label" && changed?.name === label).at(-1);
  return event && { added: event.body === "1", by: event.user?.login ?? "someone unknown", at: Date.parse(event.created_at) };
}

/** The one member an issue is assigned to by label, or why there is not one. */
export function memberOf(issue: Issue): { member?: string; problem?: string } {
  const members = issue.labels.filter(label => label.startsWith(LABEL_MEMBER_PREFIX)).map(label => label.slice(LABEL_MEMBER_PREFIX.length));
  if (members.length > 1) return { problem: `has ${members.length} member labels, and needs exactly one` };
  const [member] = members;
  if (member === undefined) return {};
  if (!Object.hasOwn(MEMBER_MODELS, member)) return { problem: `is labelled for \`${member}\`, who takes no issues` };
  return { member };
}

/**
 * What to do about the open issues. Oldest first, and never more than
 * `maxActive` at work at once: issues in progress, plus triage tabs running.
 */
export function plan(issues: readonly Issue[], tabs: readonly Tab[], owner: string, maxActive: number): Action[] {
  const actions: Action[] = [];
  const has = (issue: Issue, label: string): boolean => issue.labels.includes(label);
  const tabFor = (issue: Issue, kind: TabKind): Tab | undefined => tabs.find(tab => tab.issue === issue.number && tab.kind === kind);

  let active = issues.filter(issue => has(issue, LABEL_IN_PROGRESS) && !has(issue, LABEL_WAITING)).length + tabs.filter(tab => tab.kind === "triage" && tab.running).length;
  let triaging = tabs.some(tab => tab.kind === "triage" && tab.running);

  // Answers before new work: someone is already halfway through those.
  const oldestFirst = [...issues].sort((a, b) => Number(has(b, LABEL_WAITING)) - Number(has(a, LABEL_WAITING)) || a.number - b.number);

  for (const issue of oldestFirst) {
    const { member, problem } = memberOf(issue);
    if (problem) {
      actions.push({ type: "note", issue, text: problem });
      continue;
    }

    let released = false;
    if (has(issue, LABEL_READY)) {
      const release = lastLabelChange(issue, LABEL_READY);
      released = release?.added === true && release.by === owner;
      if (!released) {
        actions.push({ type: "unrelease", issue, by: release?.by ?? "someone unknown" });
        // Nothing else this run: work under way on it is a person's to look at.
        continue;
      }
    }
    const kind: TabKind = released && member ? "build" : "triage";
    const assignee = kind === "build" && member ? member : TRIAGE_MEMBER;

    if (has(issue, LABEL_WAITING)) {
      const asked = lastLabelChange(issue, LABEL_WAITING)?.at;
      const answered = asked !== undefined && issue.timeline.some(event => event.type === "comment" && event.user?.login === owner && Date.parse(event.created_at) > asked);
      if (!answered) continue;
      if (active >= maxActive) {
        actions.push({ type: "note", issue, text: "is answered, and waits for a free slot" });
        continue;
      }
      actions.push({ type: "resume", issue, member: assignee, kind, tab: tabFor(issue, kind)?.id ?? null });
      active++;
      continue;
    }

    if (has(issue, LABEL_IN_PROGRESS)) {
      if (!tabFor(issue, "build")) actions.push({ type: "note", issue, text: "is in progress but has no open tab; it holds a slot until the label is removed" });
      continue;
    }

    if (kind === "triage") {
      // A member label without `ready` is triaged and waits for its release.
      if (member || !(has(issue, LABEL_TRIAGE) || released)) continue;
      if (tabFor(issue, "triage")) {
        if (!tabFor(issue, "triage")?.running) actions.push({ type: "note", issue, text: "was triaged but still has no member label; archive its tab to have it triaged again" });
        continue;
      }
      if (triaging) continue;
    }
    if (active >= maxActive) {
      actions.push({ type: "note", issue, text: "waits for a free slot" });
      continue;
    }
    actions.push({ type: "start", issue, member: assignee, kind });
    active++;
    if (kind === "triage") triaging = true;
  }
  return actions;
}

const nameOf = (member: string): string => member.charAt(0).toUpperCase() + member.slice(1);

/** What a new tab is told. `ref` is `owner/name#number`. */
export function promptFor(ref: string, number: number, member: string, kind: TabKind, owner: string, resumed: boolean): string {
  const fj = `scripts/fj-as ${member}`;
  const name = nameOf(member);
  const shared = [
    `Read the issue and its comments first: \`${fj} issue view '${ref}'\`, then \`${fj} issue view '${ref}' comments\`. Follow .squad/routing.md, and the team decisions, which you read with \`squad_state_read decisions.md\`.`,
    `This checkout is shared by every Squad tab. Never edit it. Bring it up to date before anything else with \`git fetch origin main && git switch --detach origin/main\`.`,
    `If you need an answer from David: comment the question as ${name}, run \`${fj} issue assign '${ref}' ${owner}\` and \`${fj} issue edit '${ref}' labels --add ${LABEL_WAITING}\`, then stop. The answer resumes this tab.`,
  ];
  if (resumed) shared.unshift("Work on this was paused for a question, and David has answered it in the comments. The earlier tab is gone, so look for its branch, worktree and pull request before starting over.");

  if (kind === "triage") {
    return [
      `${name}, triage issue ${ref}.`,
      ...shared,
      `Check it is clear, add acceptance criteria as a comment, and give it exactly one owner with \`${fj} issue edit '${ref}' labels --add ${LABEL_MEMBER_PREFIX}<member>\`. Never add \`${LABEL_READY}\`: only David releases work. Build nothing.`,
    ].join("\n\n");
  }
  return [
    `${name}, take issue ${ref}. David has released it for building.`,
    ...shared,
    `Work in a worktree of its own: \`git worktree add -b squad/issue-${number} ../squad-issue-${number} origin/main\`. Neo reviews before anything merges, and the merge rules in the team decisions (\`squad_state_read decisions.md\`) decide who merges.`,
    "The pull request goes to GitHub, which is public, and the issue is private: describe the change, and do not quote the issue or name anything only it names.",
    `Subscribe this tab to the pull request so its merge wakes you. After the merge, check the change is live and working, say so in a comment, close the issue with \`${fj} issue close '${ref}'\`, and remove the worktree and its branch.`,
  ].join("\n\n");
}

export interface Forge {
  openIssues(): Promise<Issue[]>;
  addLabel(issue: number, label: string): Promise<void>;
  removeLabel(issue: number, label: string): Promise<void>;
}

export interface Paseo {
  tabs(): Promise<Tab[]>;
  start(options: { title: string; model: string; issue: number; kind: TabKind; prompt: string }): Promise<void>;
  send(tab: string, message: string): Promise<void>;
}

export interface RunOptions {
  repository: string;
  owner: string;
  maxActive: number;
  dryRun: boolean;
  log: (line: string) => void;
}

/** One run. A failed action does not stop the others; it fails the run at the end. */
export async function run(forge: Forge, paseo: Paseo, options: RunOptions): Promise<void> {
  const { repository, owner, dryRun, log } = options;
  const [issues, tabs] = await Promise.all([forge.openIssues(), paseo.tabs()]);
  const actions = plan(issues, tabs, owner, options.maxActive);
  log(`${issues.length} open issues, ${tabs.length} Squad tabs, ${actions.filter(action => action.type !== "note").length} things to do${dryRun ? " (dry run: nothing is changed)" : ""}`);

  const failures: string[] = [];
  for (const action of actions) {
    const { number, title } = action.issue;
    const would = dryRun ? "would " : "";
    if (action.type === "note") {
      log(`#${number} ${action.text}`);
      continue;
    }
    if (action.type === "unrelease") log(`#${number} ${would}remove \`${LABEL_READY}\`: added by ${action.by}, not ${owner}`);
    else log(`#${number} ${would}${action.type} ${action.member} (${action.kind})`);
    if (dryRun) continue;

    try {
      if (action.type === "unrelease") {
        await forge.removeLabel(number, LABEL_READY);
        continue;
      }
      const { member, kind } = action;
      const open = (resumed: boolean): Promise<void> =>
        paseo.start({
          title: `${nameOf(member)} #${number}: ${title}`.slice(0, TAB_TITLE_LENGTH),
          model: MEMBER_MODELS[member] ?? MEMBER_MODELS[TRIAGE_MEMBER]!,
          issue: number,
          kind,
          prompt: promptFor(`${repository}#${number}`, number, member, kind, owner, resumed),
        });

      if (action.type === "resume") {
        // The tab first: if this fails, the label still says it is waiting and
        // the next run tries again.
        if (action.tab) await paseo.send(action.tab, `David answered on ${repository}#${number}. Read the new comments and carry on.`);
        else await open(true);
        if (kind === "build") await forge.addLabel(number, LABEL_IN_PROGRESS);
        await forge.removeLabel(number, LABEL_WAITING);
      } else if (kind === "build") {
        // The label first, so a run that dies in between cannot open two tabs.
        await forge.addLabel(number, LABEL_IN_PROGRESS);
        try {
          await open(false);
        } catch (error) {
          await forge.removeLabel(number, LABEL_IN_PROGRESS);
          throw error;
        }
      } else await open(false);
    } catch (error) {
      failures.push(`#${number}: ${error instanceof Error ? error.message : String(error)}`);
    }
  }
  if (failures.length > 0) throw new Error(failures.join("\n"));
}

/** The forge, as Ralph's own account. Errors never carry the token. */
export function forgeClient(baseUrl: string, repository: string, token: string): Forge {
  const request = async (method: string, path: string, body?: unknown): Promise<unknown> => {
    const response = await fetch(`${baseUrl}/api/v1/repos/${repository}${path}`, {
      method,
      headers: { Authorization: `token ${token}`, ...(body === undefined ? {} : { "Content-Type": "application/json" }) },
      body: body === undefined ? undefined : JSON.stringify(body),
      signal: AbortSignal.timeout(REQUEST_TIMEOUT_MS),
    });
    if (!response.ok) throw new Error(`Forgejo ${method} ${path}: HTTP ${response.status}`);
    const text = await response.text();
    return text ? JSON.parse(text) : undefined;
  };
  const all = async <T>(path: string): Promise<T[]> => {
    const items: T[] = [];
    for (let page = 1; page <= MAX_PAGES; page++) {
      const batch = ((await request("GET", `${path}${path.includes("?") ? "&" : "?"}limit=${PAGE_SIZE}&page=${page}`)) ?? []) as T[];
      items.push(...batch);
      if (batch.length < PAGE_SIZE) return items;
    }
    throw new Error(`Forgejo ${path} did not end within ${MAX_PAGES} pages`);
  };

  return {
    async openIssues() {
      const open = await all<{ number: number; title: string; labels?: { name: string }[] | null }>("/issues?state=open&type=issues");
      return Promise.all(
        open.map(async ({ number, title, labels }) => {
          const names = (labels ?? []).map(label => label.name);
          const needsHistory = names.includes(LABEL_READY) || names.includes(LABEL_WAITING);
          return { number, title, labels: names, timeline: needsHistory ? await all<TimelineEvent>(`/issues/${number}/timeline`) : [] };
        }),
      );
    },
    async addLabel(issue, label) {
      await request("POST", `/issues/${issue}/labels`, { labels: [label] });
    },
    async removeLabel(issue, label) {
      await request("DELETE", `/issues/${issue}/labels/${encodeURIComponent(label)}`);
    },
  };
}

/** The four calls Ralph makes on Paseo's own client (`@getpaseo/client`). */
export interface PaseoConnection {
  fetchAgents(options: { page: { limit: number; cursor?: string } }): Promise<{
    entries: { agent: { id: string; status: string; labels?: Record<string, string> } }[];
    pageInfo: { nextCursor: string | null };
  }>;
  fetchWorkspaces(options: { page: { limit: number; cursor?: string } }): Promise<{
    entries: { id: string; name: string; workspaceDirectory: string }[];
    pageInfo: { nextCursor: string | null };
  }>;
  createAgent(options: { provider: string; model: string; modeId: string; cwd: string; workspaceId: string; title: string; labels: Record<string, string>; initialPrompt: string }): Promise<unknown>;
  sendAgentMessage(agentId: string, text: string, options: { activeTurnBehavior: "queue" }): Promise<unknown>;
}

/** Everything a listing holds, page by page. */
async function everyPage<T>(what: string, fetchPage: (page: { limit: number; cursor?: string }) => Promise<{ entries: T[]; pageInfo: { nextCursor: string | null } }>): Promise<T[]> {
  const entries: T[] = [];
  let cursor: string | undefined;
  for (let page = 1; page <= MAX_PAGES; page++) {
    const batch = await fetchPage({ limit: PASEO_PAGE_SIZE, ...(cursor ? { cursor } : {}) });
    entries.push(...batch.entries);
    if (!batch.pageInfo.nextCursor) return entries;
    cursor = batch.pageInfo.nextCursor;
  }
  throw new Error(`Paseo's ${what} did not end within ${MAX_PAGES} pages`);
}

export function paseoClient(connection: PaseoConnection, workspaceName: string): Paseo {
  return {
    async tabs() {
      const agents = await everyPage("tabs", page => connection.fetchAgents({ page }));
      return agents.flatMap(({ agent: { id, status, labels } }) => {
        const issue = Number(labels?.[TAB_LABEL_ISSUE]);
        const kind = labels?.[TAB_LABEL_KIND];
        return Number.isInteger(issue) && issue > 0 && (kind === "build" || kind === "triage") ? [{ id, issue, kind, running: status === "running" }] : [];
      });
    },
    async start({ title, model: providerModel, issue, kind, prompt }) {
      const workspaces = (await everyPage("workspaces", page => connection.fetchWorkspaces({ page }))).filter(workspace => workspace.name === workspaceName);
      const [workspace] = workspaces;
      if (!workspace || workspaces.length > 1) throw new Error(`Paseo has ${workspaces.length} workspaces named \`${workspaceName}\`, and needs exactly one`);
      const [provider, model] = providerModel.split("/");
      if (!provider || !model) throw new Error(`\`${providerModel}\` is not <provider>/<model>`);
      await connection.createAgent({
        provider,
        model,
        // A classifier answers permission prompts, as for the daily triage.
        modeId: "auto",
        cwd: workspace.workspaceDirectory,
        workspaceId: workspace.id,
        title,
        labels: { [TAB_LABEL_ISSUE]: String(issue), [TAB_LABEL_KIND]: kind },
        initialPrompt: prompt,
      });
    },
    async send(tab, message) {
      await connection.sendAgentMessage(tab, message, { activeTurnBehavior: "queue" });
    },
  };
}

function required(name: string): string {
  const value = process.env[name];
  if (!value) throw new Error(`${name} is not set`);
  return value;
}

async function main(): Promise<void> {
  const repository = required("SQUAD_REPOSITORY");
  // By address, not name: Paseo refuses a Host header outside PASEO_HOSTNAMES,
  // and always allows an IP.
  const { address } = await lookup(required("PASEO_SERVICE"), { family: 4 });
  // Imported here, so the tests need no package.
  const { createLeanHostClient } = await import("@getpaseo/client/node/lean");
  const connection = createLeanHostClient(`${address}:${PASEO_PORT}`, {
    password: required("PASEO_PASSWORD"),
    clientId: "squad-ralph",
    clientType: "cli",
    connectTimeoutMs: PASEO_CONNECT_TIMEOUT_MS,
    reconnect: { enabled: false },
  });
  await connection.connect();
  try {
    await run(forgeClient(required("FORGEJO_URL"), repository, required("FORGEJO_TOKEN")), paseoClient(connection, required("PASEO_WORKSPACE")), {
      repository,
      owner: required("SQUAD_OWNER"),
      maxActive: Number(required("MAX_ACTIVE")),
      // Anything but an explicit `false` is a dry run.
      dryRun: process.env.DRY_RUN !== "false",
      log: line => console.log(line),
    });
  } finally {
    await connection.close();
  }
}

// The real path: a ConfigMap mounts its files as links, and Node follows them.
if (process.argv[1] && import.meta.url === pathToFileURL(realpathSync(process.argv[1])).href) {
  main().catch((error: unknown) => {
    console.error(error instanceof Error ? error.message : String(error));
    process.exitCode = 1;
  });
}
