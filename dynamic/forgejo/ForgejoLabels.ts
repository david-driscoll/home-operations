/**
 * A set of issue labels on one Forgejo repository. The Forgejo provider has no
 * label resource.
 *
 * Labels are matched by name: a missing one is created, one whose colour or
 * description differs is edited, and any label not listed is left alone.
 * Removing one from the list, or deleting the resource, leaves it on the
 * repository, because deleting a label takes it off every issue.
 */
import * as pulumi from "@pulumi/pulumi";
import { forgejoRequest } from "./request.ts";

export interface ForgejoLabel {
  name: string;
  /** Six hex digits, no `#`. */
  color: string;
  description: string;
}

export interface ForgejoLabelsArgs {
  /** e.g. `https://git.example.com`, without `/api/v1`. */
  baseUrl: pulumi.Input<string>;
  adminUsername: pulumi.Input<string>;
  adminPassword: pulumi.Input<string>;
  owner: pulumi.Input<string>;
  repository: pulumi.Input<string>;
  labels: pulumi.Input<ForgejoLabel[]>;
}

interface ProviderInputs {
  baseUrl: string;
  adminUsername: string;
  adminPassword: string;
  owner: string;
  repository: string;
  labels: ForgejoLabel[];
}

const LABEL_PAGE_SIZE = 50;

/** Forgejo returns colours without `#` and in lower case. */
function sameLabel(a: ForgejoLabel, b: ForgejoLabel): boolean {
  return a.color.replace("#", "").toLowerCase() === b.color.replace("#", "").toLowerCase() && a.description === b.description;
}

async function reconcileLabels(inputs: ProviderInputs): Promise<void> {
  const credentials = { username: inputs.adminUsername, password: inputs.adminPassword };
  const path = `/repos/${encodeURIComponent(inputs.owner)}/${encodeURIComponent(inputs.repository)}/labels`;
  const live = new Map<string, ForgejoLabel & { id: number }>();
  for (let page = 1; ; page++) {
    const labels = (await forgejoRequest(inputs.baseUrl, credentials, "GET", `${path}?limit=${LABEL_PAGE_SIZE}&page=${page}`)) as (ForgejoLabel & { id: number })[];
    for (const label of labels) live.set(label.name, label);
    if (labels.length < LABEL_PAGE_SIZE) break;
  }
  for (const label of inputs.labels) {
    const current = live.get(label.name);
    const body = { name: label.name, color: `#${label.color}`, description: label.description };
    if (!current) await forgejoRequest(inputs.baseUrl, credentials, "POST", path, body);
    else if (!sameLabel(current, label)) await forgejoRequest(inputs.baseUrl, credentials, "PATCH", `${path}/${current.id}`, body);
  }
}

export const forgejoLabelsProvider: pulumi.dynamic.ResourceProvider = {
  async diff(_id: string, olds: ProviderInputs, news: ProviderInputs) {
    const replaces = [...(olds.owner === news.owner ? [] : ["owner"]), ...(olds.repository === news.repository ? [] : ["repository"])];
    const key = (labels: ForgejoLabel[]) => JSON.stringify(labels.map(label => [label.name, label.color, label.description]));
    return { changes: replaces.length > 0 || key(olds.labels) !== key(news.labels), replaces };
  },
  async create(inputs: ProviderInputs) {
    await reconcileLabels(inputs);
    return { id: `${inputs.owner}/${inputs.repository}`, outs: inputs };
  },
  async update(_id: string, _olds: ProviderInputs, news: ProviderInputs) {
    await reconcileLabels(news);
    return { outs: news };
  },
  async delete() {
    // Nothing: see the header.
  },
};

export class ForgejoLabels extends pulumi.dynamic.Resource {
  constructor(name: string, args: ForgejoLabelsArgs, opts?: pulumi.CustomResourceOptions) {
    super(forgejoLabelsProvider, name, args, { additionalSecretOutputs: ["adminPassword"], ...opts });
  }
}
