/**
 * node --test dynamic/forgejo/forgejo.test.ts
 *
 * Both dynamic resources against a stand-in for Forgejo's API.
 */

import assert from "node:assert/strict";
import { createServer, type IncomingMessage } from "node:http";
import type { AddressInfo } from "node:net";
import { after, before, beforeEach, describe, it } from "node:test";
import { forgejoLabelsProvider } from "./ForgejoLabels.ts";
import { forgejoUserAvatarProvider } from "./ForgejoUserAvatar.ts";

interface Call {
  user: string;
  method: string;
  url: string;
  body: unknown;
}

const calls: Call[] = [];
let liveLabels: { id: number; name: string; color: string; description: string }[] = [];
let failWith: number | undefined;
let baseUrl = "";

async function readBody(request: IncomingMessage): Promise<unknown> {
  let text = "";
  for await (const chunk of request) text += String(chunk);
  return text ? JSON.parse(text) : undefined;
}

const server = createServer(async (request, response) => {
  const user =
    Buffer.from((request.headers.authorization ?? "").replace("Basic ", ""), "base64")
      .toString()
      .split(":")[0] ?? "";
  calls.push({ user, method: request.method ?? "", url: request.url ?? "", body: await readBody(request) });
  if (failWith) return void response.writeHead(failWith).end("nope");
  if (request.url === "/api/v1/user/avatar") return void response.writeHead(204).end();
  response.setHeader("Content-Type", "application/json");
  if (request.url?.includes("/git/blobs/")) return void response.end(JSON.stringify({ encoding: "base64", content: "cGljdHVyZQ==" }));
  response.end(JSON.stringify(request.method === "GET" ? liveLabels : {}));
});

before(async () => {
  await new Promise<void>(resolve => server.listen(0, "127.0.0.1", resolve));
  baseUrl = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
});
after(() => server.close());
beforeEach(() => {
  calls.length = 0;
  liveLabels = [];
  failWith = undefined;
});

const admin = { adminUsername: "boss", adminPassword: "admin-secret" };

describe("ForgejoUserAvatar", () => {
  const inputs = () => ({ baseUrl, ...admin, login: "neo", password: "bot-secret", sourceOwner: "org", sourceRepository: "repo", blobSha: "abc" });

  it("reads the picture as the admin and sets it as the bot", async () => {
    await forgejoUserAvatarProvider.create?.(inputs());
    assert.deepEqual(calls, [
      { user: "boss", method: "GET", url: "/api/v1/repos/org/repo/git/blobs/abc", body: undefined },
      { user: "neo", method: "POST", url: "/api/v1/user/avatar", body: { image: "cGljdHVyZQ==" } },
    ]);
  });

  it("changes for a new picture, not for a rotated password", async () => {
    const olds = inputs();
    assert.equal((await forgejoUserAvatarProvider.diff?.("neo", olds, { ...olds, adminPassword: "rotated", password: "rotated" }))?.changes, false);
    assert.equal((await forgejoUserAvatarProvider.diff?.("neo", olds, { ...olds, blobSha: "def" }))?.changes, true);
  });

  it("keeps credentials out of errors", async () => {
    failWith = 403;
    await assert.rejects(
      async () => forgejoUserAvatarProvider.create?.(inputs()),
      (error: Error) => error.message.includes("HTTP 403") && !JSON.stringify([error.message, error.stack]).match(/secret|Basic/),
    );
  });
});

describe("ForgejoLabels", () => {
  it("creates missing labels, edits changed ones and leaves the rest", async () => {
    liveLabels = [
      { id: 1, name: "same", color: "AABBCC", description: "ok" },
      { id: 2, name: "stale", color: "000000", description: "old" },
      { id: 3, name: "by-hand", color: "111111", description: "" },
    ];
    await forgejoLabelsProvider.create?.({
      baseUrl,
      ...admin,
      owner: "org",
      repository: "squad",
      labels: [
        { name: "same", color: "aabbcc", description: "ok" },
        { name: "stale", color: "ffffff", description: "new" },
        { name: "squad:neo", color: "bfd4f2", description: "Neo" },
      ],
    });
    assert.deepEqual(
      calls.slice(1).map(call => [call.method, call.url, call.body]),
      [
        ["PATCH", "/api/v1/repos/org/squad/labels/2", { name: "stale", color: "#ffffff", description: "new" }],
        ["POST", "/api/v1/repos/org/squad/labels", { name: "squad:neo", color: "#bfd4f2", description: "Neo" }],
      ],
    );
  });
});
