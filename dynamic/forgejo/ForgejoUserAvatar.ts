/**
 * A Forgejo account's avatar, taken from a file in a repository on the same
 * forge. The Forgejo provider has no avatar resource.
 *
 * The image is named by its git blob sha, not carried as an input: a new image
 * is a new sha, so the diff is exact, and no picture ends up in Pulumi state.
 *
 * Two credentials, because two accounts are involved. The admin reads the blob
 * (the bot may not be able to see the source repository), and the bot sets its
 * own avatar, since `/user/avatar` only ever changes the caller's.
 *
 * Deleting the resource leaves the avatar as it is.
 */
import * as pulumi from "@pulumi/pulumi";
import { forgejoRequest } from "./request.ts";

export interface ForgejoUserAvatarArgs {
  /** e.g. `https://git.example.com`, without `/api/v1`. */
  baseUrl: pulumi.Input<string>;
  adminUsername: pulumi.Input<string>;
  adminPassword: pulumi.Input<string>;
  /** The account whose avatar this is. */
  login: pulumi.Input<string>;
  password: pulumi.Input<string>;
  /** The repository holding the image. */
  sourceOwner: pulumi.Input<string>;
  sourceRepository: pulumi.Input<string>;
  /** Git blob sha of a PNG, JPEG, GIF or WebP file. Forgejo does not take SVG. */
  blobSha: pulumi.Input<string>;
}

interface ProviderInputs {
  baseUrl: string;
  adminUsername: string;
  adminPassword: string;
  login: string;
  password: string;
  sourceOwner: string;
  sourceRepository: string;
  blobSha: string;
}

async function uploadAvatar(inputs: ProviderInputs): Promise<void> {
  const path = `/repos/${encodeURIComponent(inputs.sourceOwner)}/${encodeURIComponent(inputs.sourceRepository)}/git/blobs/${encodeURIComponent(inputs.blobSha)}`;
  const blob = (await forgejoRequest(inputs.baseUrl, { username: inputs.adminUsername, password: inputs.adminPassword }, "GET", path)) as { content?: string; encoding?: string };
  if (blob.encoding !== "base64" || !blob.content) {
    throw new Error(`Forgejo blob ${inputs.blobSha} for ${inputs.login}'s avatar has no base64 content`);
  }
  await forgejoRequest(inputs.baseUrl, { username: inputs.login, password: inputs.password }, "POST", "/user/avatar", { image: blob.content });
}

export const forgejoUserAvatarProvider: pulumi.dynamic.ResourceProvider = {
  // Only the picture and whose it is. A rotated admin password is not a reason
  // to upload the same image again.
  async diff(_id: string, olds: ProviderInputs, news: ProviderInputs) {
    const replaces = olds.login === news.login ? [] : ["login"];
    return { changes: replaces.length > 0 || olds.blobSha !== news.blobSha, replaces };
  },
  async create(inputs: ProviderInputs) {
    await uploadAvatar(inputs);
    return { id: inputs.login, outs: inputs };
  },
  async update(_id: string, _olds: ProviderInputs, news: ProviderInputs) {
    await uploadAvatar(news);
    return { outs: news };
  },
  async delete() {
    // Nothing: the account is deactivated with its own resource.
  },
};

export class ForgejoUserAvatar extends pulumi.dynamic.Resource {
  constructor(name: string, args: ForgejoUserAvatarArgs, opts?: pulumi.CustomResourceOptions) {
    super(forgejoUserAvatarProvider, name, args, { additionalSecretOutputs: ["adminPassword", "password"], ...opts });
  }
}
