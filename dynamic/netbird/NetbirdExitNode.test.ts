/**
 * node --test dynamic/netbird/NetbirdExitNode.test.ts
 */

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { exitNodeDiff, exitNodeIdForName, exitNodeRequest } from "./NetbirdExitNode.ts";

const inputs = { managementUrl: "https://netbird.example.test", token: "t", name: "exit-home", description: "d", peerIds: ["p1", "p2"], metric: 9999, autoApply: false };

describe("exitNodeRequest", () => {
  it("sends auto_apply even when false, since management reads a missing one as true", () => {
    assert.deepEqual(exitNodeRequest(inputs), {
      name: "exit-home",
      description: "d",
      enabled: true,
      auto_apply: false,
      peers: [
        { peer_id: "p1", metric: 9999, enabled: true },
        { peer_id: "p2", metric: 9999, enabled: true },
      ],
    });
  });
});

describe("exitNodeDiff", () => {
  it("updates in place when the peers change, and ignores their order", () => {
    assert.deepEqual(exitNodeDiff(inputs, { ...inputs, peerIds: ["p1", "p3"] }), { changes: true, replaces: [] });
    assert.deepEqual(exitNodeDiff(inputs, { ...inputs, peerIds: ["p2", "p1"] }), { changes: false, replaces: [] });
  });

  it("replaces only for another server", () => {
    assert.deepEqual(exitNodeDiff(inputs, { ...inputs, managementUrl: "https://other.example.test" }).replaces, ["managementUrl"]);
    assert.deepEqual(exitNodeDiff(inputs, { ...inputs, token: "rotated" }), { changes: true, replaces: [] });
  });
});

describe("exitNodeIdForName", () => {
  it("finds the exit node to adopt, by management's case-insensitive name rule", () => {
    assert.equal(exitNodeIdForName([{ id: "e1", name: "Exit-Home" }], "exit-home"), "e1");
    assert.equal(exitNodeIdForName([{ id: "e1", name: "exit-ocracoke" }], "exit-home"), undefined);
  });
});
