/**
 * A NetBird exit node (management v0.86.0, `/api/exit-nodes`), which the
 * Terraform provider (0.0.11) has no resource for. Plain CRUD.
 *
 * Who may use it is not set here: a policy whose rule's destination resource
 * is `{ id, type: EXIT_NODE_RESOURCE_TYPE }` decides (stacks/netbird, section
 * 9). Management deletes those policies along with the exit node.
 *
 * It names peers by ID, not by group, and a peer can be in one exit node only.
 * So it suits peers that keep their identity (the Dockge gateways). A pod that
 * enrols afresh on every restart would leave it pointing at a peer that is gone.
 *
 * Create adopts an exit node that already has the name, so losing this
 * resource's state does not wedge the stack on management's unique-name check.
 */
import * as pulumi from "@pulumi/pulumi";

/** The policy rule resource type that targets an exit node. */
export const EXIT_NODE_RESOURCE_TYPE = "exit_node";

export interface NetbirdExitNodeArgs {
  /** `https://netbird.<root domain>`. */
  managementUrl: pulumi.Input<string>;
  /** An admin PAT. */
  token: pulumi.Input<string>;
  /** Shown in the client, which also stores the user's choice by it. */
  name: pulumi.Input<string>;
  description: pulumi.Input<string>;
  /** The peers that route its traffic, all enabled. At least one. */
  peerIds: pulumi.Input<string[]>;
  /** The same for every peer, so clients pick between them by latency. */
  metric: pulumi.Input<number>;
  /** false: offered in the client, never selected on its own. */
  autoApply: pulumi.Input<boolean>;
}

interface ProviderInputs {
  managementUrl: string;
  token: string;
  name: string;
  description: string;
  peerIds: string[];
  metric: number;
  autoApply: boolean;
}

interface ExitNodeSummary {
  id: string;
  name: string;
}

/** The api.ExitNodeRequest body. */
export function exitNodeRequest(inputs: Omit<ProviderInputs, "managementUrl" | "token">) {
  return {
    name: inputs.name,
    description: inputs.description,
    enabled: true,
    // Always sent: management reads an omitted auto_apply as true.
    auto_apply: inputs.autoApply,
    peers: inputs.peerIds.map(peerId => ({ peer_id: peerId, metric: inputs.metric, enabled: true })),
  };
}

/** The id of the exit node already called `name`; management compares names case-insensitively. */
export function exitNodeIdForName(nodes: ExitNodeSummary[], name: string): string | undefined {
  return nodes.find(node => node.name.toLowerCase() === name.toLowerCase())?.id;
}

/** A PUT for anything but the server. Peer order means nothing to management. */
export function exitNodeDiff(olds: ProviderInputs, news: ProviderInputs): pulumi.dynamic.DiffResult {
  const replaces = olds.managementUrl === news.managementUrl ? [] : ["managementUrl"];
  const body = (inputs: ProviderInputs) => JSON.stringify(exitNodeRequest({ ...inputs, peerIds: [...inputs.peerIds].sort() }));
  return { changes: replaces.length > 0 || olds.token !== news.token || body(olds) !== body(news), replaces };
}

const EXIT_NODES = "/api/exit-nodes";

async function netbirdRequest(inputs: Pick<ProviderInputs, "managementUrl" | "token">, method: "GET" | "POST" | "PUT" | "DELETE", path: string, body?: unknown): Promise<unknown> {
  const response = await fetch(`${inputs.managementUrl.replace(/\/+$/, "")}${path}`, {
    method,
    headers: { Authorization: `Token ${inputs.token}`, Accept: "application/json", ...(body === undefined ? {} : { "Content-Type": "application/json" }) },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (method === "DELETE" && response.status === 404) return undefined;
  if (response.status === 404 && path === EXIT_NODES) throw new Error(`NetBird ${method} ${path}: HTTP 404. Exit nodes need management v0.86.0 or later (components/netbird/compose.yaml).`);
  if (!response.ok) {
    const detail = await response.text().catch(() => "");
    throw new Error(`NetBird ${method} ${path}: HTTP ${response.status} ${response.statusText} ${detail}`.trim());
  }
  return method === "DELETE" ? undefined : response.json();
}

const provider: pulumi.dynamic.ResourceProvider = {
  async create(inputs: ProviderInputs) {
    const existing = exitNodeIdForName((await netbirdRequest(inputs, "GET", EXIT_NODES)) as ExitNodeSummary[], inputs.name);
    const saved = (await (existing
      ? netbirdRequest(inputs, "PUT", `${EXIT_NODES}/${encodeURIComponent(existing)}`, exitNodeRequest(inputs))
      : netbirdRequest(inputs, "POST", EXIT_NODES, exitNodeRequest(inputs)))) as ExitNodeSummary;
    return { id: saved.id, outs: inputs };
  },
  async diff(_id: string, olds: ProviderInputs, news: ProviderInputs) {
    return exitNodeDiff(olds, news);
  },
  async update(id: string, _olds: ProviderInputs, news: ProviderInputs) {
    await netbirdRequest(news, "PUT", `${EXIT_NODES}/${encodeURIComponent(id)}`, exitNodeRequest(news));
    return { outs: news };
  },
  async delete(id: string, olds: ProviderInputs) {
    await netbirdRequest(olds, "DELETE", `${EXIT_NODES}/${encodeURIComponent(id)}`);
  },
};

export class NetbirdExitNode extends pulumi.dynamic.Resource {
  constructor(name: string, args: NetbirdExitNodeArgs, opts?: pulumi.CustomResourceOptions) {
    // The token as a secret INPUT too, as in NetbirdPrivateService.
    super(provider, name, { ...args, token: pulumi.secret(args.token) }, { additionalSecretOutputs: ["token"], ...opts });
  }
}
