/**
 * node --test components/gatusOutpostCoverage.test.ts
 *
 * addGatusInstances warns for every application outpostOnlyGatusChecks
 * reports, so these cases decide which forward_single apps are flagged as
 * watching only the authentik login page.
 */

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import type { ApplicationDefinitionSchema, GatusDefinition } from "@openapi/application-definition.js";
import { checkReachesApp, outpostOnlyGatusChecks, skipPathPatterns } from "./gatusOutpostCoverage.ts";

const HOST = "https://app.example.com";

function definition(proxy: { mode?: "proxy" | "forward_single" | "forward_domain"; skipPathRegex?: string; externalHost?: string } | undefined): ApplicationDefinitionSchema {
  return {
    apiVersion: "driscoll.dev/v1",
    kind: "ApplicationDefinition",
    metadata: { name: "app" },
    spec: {
      name: "App",
      category: "Applications",
      url: HOST,
      ...(proxy ? { authentik: { proxy: { externalHost: HOST, ...proxy } } } : {}),
    },
  } as unknown as ApplicationDefinitionSchema;
}

const check = (url: string, ...conditions: string[]): GatusDefinition => ({ url, conditions: (conditions.length ? conditions : ["[STATUS] == 200"]) as [string, ...string[]] });

describe("skipPathPatterns", () => {
  it("returns one trimmed pattern per non-empty line", () => {
    const patterns = skipPathPatterns("^/ping$\n\n  ^/api/.*$  \n");
    assert.equal(patterns.length, 2);
    assert.deepEqual(
      ["/ping", "/api/v1", "/other"].map(path => patterns.some(p => p.test(path))),
      [true, true, false],
    );
  });

  it("drops a line that is not a valid regex", () => {
    const patterns = skipPathPatterns("^/ping$\n(unclosed");
    assert.equal(patterns.length, 1);
    assert.equal(patterns[0]?.test("/ping"), true);
  });

  it("returns nothing when unset", () => {
    assert.deepEqual(skipPathPatterns(undefined), []);
  });
});

describe("checkReachesApp", () => {
  it("matches the path only, as authentik does for forward_single", () => {
    assert.equal(checkReachesApp(check(`${HOST}/api?mode=version`), skipPathPatterns("^/api$")), true);
  });

  it("treats a [BODY] condition as reaching the app", () => {
    assert.equal(checkReachesApp(check(`${HOST}/`, "[STATUS] == 200", "[BODY].status == ok"), []), true);
  });

  it("does not count a path outside the carve-out", () => {
    assert.equal(checkReachesApp(check(`${HOST}/ping`), skipPathPatterns("^/api([/?].*)?$")), false);
  });
});

describe("outpostOnlyGatusChecks", () => {
  it("reports a forward_single app whose only check is the login page", () => {
    assert.deepEqual(outpostOnlyGatusChecks(definition({ mode: "forward_single" }), [check(HOST)]), { host: "app.example.com", paths: ["/"] });
  });

  it("reports a carve-out that does not cover the checked path", () => {
    const result = outpostOnlyGatusChecks(definition({ mode: "forward_single", skipPathRegex: "^/api([/?].*)?$" }), [check(`${HOST}/ping`)]);
    assert.deepEqual(result?.paths, ["/ping"]);
  });

  it("accepts a check on a carved-out health path", () => {
    assert.equal(outpostOnlyGatusChecks(definition({ mode: "forward_single", skipPathRegex: "^/ping$" }), [check(`${HOST}/ping`)]), undefined);
  });

  it("accepts an outpost-level check paired with one that reaches the app", () => {
    const endpoints = [check(HOST), check(`${HOST}/api/ping`)];
    assert.equal(outpostOnlyGatusChecks(definition({ mode: "forward_single", skipPathRegex: "^/(mcp|api/ping)([/?].*)?$" }), endpoints), undefined);
  });

  it("ignores checks on another host", () => {
    assert.equal(outpostOnlyGatusChecks(definition({ mode: "forward_single" }), [check("https://other.example.com/")]), undefined);
  });

  it("compares hosts case-insensitively", () => {
    assert.deepEqual(outpostOnlyGatusChecks(definition({ mode: "forward_single" }), [check("https://APP.example.com/")])?.host, "app.example.com");
  });

  it("ignores apps that are not forward_single", () => {
    for (const proxy of [undefined, { mode: "proxy" as const }, { mode: "forward_domain" as const }]) {
      assert.equal(outpostOnlyGatusChecks(definition(proxy), [check(HOST)]), undefined, JSON.stringify(proxy));
    }
  });

  it("ignores non-HTTP checks", () => {
    assert.equal(outpostOnlyGatusChecks(definition({ mode: "forward_single" }), [{ url: "tcp://app.example.com:22", conditions: ["[CONNECTED] == true"] }]), undefined);
  });
});
