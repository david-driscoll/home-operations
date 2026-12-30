/**
 * node --test stacks/system/forgejo-bots-cast.test.ts
 */

import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { describe, it } from "node:test";
import { assertUniqueLogins, castMembers } from "./forgejo-bots-cast.ts";

const registry = (agents: unknown, version: unknown = 1): string => JSON.stringify({ schema_version: version, agents });
const neo = { display_name: "Neo", role: "Code Reviewer", status: "active" };
const ralph = { login: "ralph", displayName: "Ralph", role: "Work Monitor" };

describe("castMembers", () => {
  it("reads this repository's own cast", () => {
    const members = castMembers("test", readFileSync(new URL("../../.squad/casting/registry.json", import.meta.url), "utf8"), [ralph]);
    assert.deepEqual(
      members.map(member => member.login),
      ["morpheus", "neo", "niobe", "oracle", "ralph", "seraph", "tank", "trinity"],
    );
  });

  it("drops members that are not active", () => {
    assert.deepEqual(castMembers("test", registry({ neo, tank: { ...neo, status: "retired" } })), [{ login: "neo", displayName: "Neo", role: "Code Reviewer" }]);
  });

  it("prefixes every login, extras included", () => {
    assert.deepEqual(
      castMembers("test", registry({ neo }), [ralph], "wb-").map(member => member.login),
      ["wb-neo", "wb-ralph"],
    );
  });

  it("refuses what it does not understand instead of returning an empty team", () => {
    assert.throws(() => castMembers("test", "<html>"), /not valid JSON/);
    assert.throws(() => castMembers("test", registry({ neo }, 2)), /schema_version 2/);
    assert.throws(() => castMembers("test", registry(undefined)), /no `agents`/);
    assert.throws(() => castMembers("test", registry({ neo: { status: "active" } })), /no display_name or role/);
  });

  it("refuses reserved, malformed and repeated logins", () => {
    assert.throws(() => castMembers("test", registry({ renovate: neo })), /reserved/);
    assert.throws(() => castMembers("test", registry({ "../neo": neo })), /not usable/);
    assert.throws(() => castMembers("test", registry({ ralph: neo }), [ralph]), /listed twice/);
  });
});

describe("assertUniqueLogins", () => {
  it("names both repositories when two teams share a login", () => {
    const members = [{ login: "neo", displayName: "Neo", role: "Reviewer" }];
    assert.throws(
      () =>
        assertUniqueLogins([
          { source: "a/one", members },
          { source: "b/two", members },
        ]),
      /a\/one and b\/two/,
    );
  });
});
