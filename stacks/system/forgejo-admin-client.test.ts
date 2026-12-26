/**
 * node --test stacks/system/forgejo-admin-client.test.ts
 *
 * A failed Forgejo API call must not carry the admin's basic-auth header into
 * the error the Pulumi program throws.
 */

import assert from "node:assert/strict";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import { after, before, describe, it } from "node:test";
import { inspect } from "node:util";
import { adminGetAllOrgs } from "@llamaduck/forgejo-ts";
import { createForgejoAdminClient, ForgejoRequestError, redactForgejoError } from "./forgejo-admin-client.ts";

const USERNAME = "forgejo-admin";
const PASSWORD = "test-password-that-must-not-leak";
const ENCODED = Buffer.from(`${USERNAME}:${PASSWORD}`).toString("base64");

/** Everything a reporter could print: inspect (own + nested props), JSON, String. */
function everythingPrintable(error: unknown): string {
  return [inspect(error, { depth: 10, showHidden: true }), JSON.stringify(error), String(error)].join("\n");
}

function assertNoCredential(error: unknown): void {
  const printable = everythingPrintable(error);
  assert.ok(!printable.includes(ENCODED), "the base64 credential leaked");
  assert.ok(!printable.includes(PASSWORD), "the password leaked");
  assert.ok(!/authorization/i.test(printable), "an Authorization header leaked");
  assert.equal((error as { config?: unknown }).config, undefined);
  assert.equal((error as { cause?: unknown }).cause, undefined);
}

describe("createForgejoAdminClient", () => {
  it("rethrows a DNS failure without the request's headers", async () => {
    const client = createForgejoAdminClient("https://git.forgejo-admin-client-test.invalid/api/v1", USERNAME, PASSWORD);
    const error = await adminGetAllOrgs({ client, query: { limit: 50 }, throwOnError: true }).then(
      () => assert.fail("expected the request to fail"),
      (e: unknown) => e,
    );

    assert.ok(error instanceof ForgejoRequestError);
    assert.equal(error.method, "GET");
    assert.equal(error.path, "/api/v1/admin/orgs");
    assert.equal(error.status, undefined);
    assert.equal(error.code, "ENOTFOUND");
    assert.match(error.message, /^Forgejo API GET \/api\/v1\/admin\/orgs failed: ENOTFOUND/);
    assertNoCredential(error);
  });

  describe("against a server that refuses the credential", () => {
    const server = createServer((_request, response) => {
      response.writeHead(401, { "content-type": "application/json" });
      response.end(JSON.stringify({ message: "user does not exist" }));
    });
    let baseURL = "";

    before(async () => {
      await new Promise<void>(resolve => server.listen(0, "127.0.0.1", resolve));
      baseURL = `http://127.0.0.1:${(server.address() as AddressInfo).port}/api/v1`;
    });
    after(() => server.close());

    it("rethrows an HTTP error with its status but no headers, query or body", async () => {
      const client = createForgejoAdminClient(baseURL, USERNAME, PASSWORD);
      const error = await adminGetAllOrgs({ client, query: { limit: 50 }, throwOnError: true }).then(
        () => assert.fail("expected the request to fail"),
        (e: unknown) => e,
      );

      assert.ok(error instanceof ForgejoRequestError);
      assert.equal(error.status, 401);
      assert.equal(error.path, "/api/v1/admin/orgs");
      assert.match(error.message, /^Forgejo API GET \/api\/v1\/admin\/orgs failed: HTTP 401/);
      assert.ok(!error.message.includes("limit="), "the query string leaked");
      assert.ok(!error.message.includes("user does not exist"), "the response body leaked");
      assertNoCredential(error);
    });
  });
});

describe("redactForgejoError", () => {
  it("wraps a non-axios error without keeping it as a cause", () => {
    const original = Object.assign(new Error("boom"), { headers: { Authorization: `Basic ${ENCODED}` } });
    const error = redactForgejoError(original);
    assert.equal(error.message, "Forgejo API request failed: boom");
    assertNoCredential(error);
  });
});
