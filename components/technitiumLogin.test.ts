/**
 * node --test components/technitiumLogin.test.ts
 *
 * All Technitium nodes present one authentik client, so its app has to allow
 * every node's login address, and only its owner may create it. The nodes come
 * from clusters/.
 */

import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { it } from "node:test";
import { parse } from "yaml";
import { withSharedTechnitiumLogin } from "./technitiumLogin.ts";
import { dnsPrimaryHostname, TECHNITIUM_ADMIN_PORT, TECHNITIUM_PRIMARY_CLUSTER } from "./technitiumServe.ts";

const ROOT = resolve(import.meta.dirname, "..");

it("allows every node's login address, and dns-primary's, by exact match", () => {
  const clusters = readdirSync(join(ROOT, "clusters"))
    .filter(file => file.endsWith(".yaml"))
    .map(file => parse(readFileSync(join(ROOT, "clusters", file), "utf8")).key as string);
  assert.ok(clusters.length >= 5);

  const tailnet = "$" + "{tailscaleDomain}";
  const hosts = [...clusters.flatMap(key => [`${key}.dns.\${ROOT_DOMAIN}`, `dns-${key}.${tailnet}`]), dnsPrimaryHostname(tailnet)];
  const expected = hosts.map(host => `https://${host}:${TECHNITIUM_ADMIN_PORT}/sso/callback`);

  const definition = parse(readFileSync(join(ROOT, "docker/_common/technitium/definition.yaml"), "utf8"));
  const uris: { url: string; matching_mode?: string }[] = definition.spec.authentik.oauth2.allowedRedirectUris;
  assert.deepEqual(uris.map(uri => uri.url).sort(), expected.sort());
  assert.ok(uris.every(uri => (uri.matching_mode ?? "strict") === "strict"));
});

it("creates the login on the primary's host only, and keeps everything else on the others", () => {
  const primary = parse(readFileSync(join(ROOT, "clusters", `${TECHNITIUM_PRIMARY_CLUSTER}.yaml`), "utf8"));
  assert.equal(primary.type, "dockge");

  const definition = parse(readFileSync(join(ROOT, "docker/_common/technitium/definition.yaml"), "utf8"));
  const { authentik, ...rest } = definition.spec;
  assert.ok(authentik.oauth2);
  const hosts = ["alpha-site", "celestia", "luna", "skystar"];
  const owners = hosts.filter(host => "authentik" in withSharedTechnitiumLogin(host, definition).spec);
  assert.deepEqual(owners, [TECHNITIUM_PRIMARY_CLUSTER]);
  for (const host of hosts) {
    const { authentik: _login, ...others } = withSharedTechnitiumLogin(host, definition).spec;
    assert.deepEqual(others, rest);
  }
  assert.deepEqual(rest.access_policy.groups, ["admins"]);

  const other = { ...definition, metadata: { name: "other" } };
  assert.equal(withSharedTechnitiumLogin("luna", other), other);
});

it("leaves the SSO settings out of .env, so moving the primary recreates no container", () => {
  const env = readFileSync(join(ROOT, "docker/_common/technitium/.env"), "utf8");
  assert.doesNotMatch(env, /^DNS_SERVER_SSO_/m);
});

it("gives Equestria's node no login of its own, and keeps its Library entry, access and checks", () => {
  const dir = join(ROOT, "kubernetes/apps/equestria/dns/technitium");
  const definition = parse(readFileSync(join(dir, "definition.yaml"), "utf8"));
  assert.equal(definition.metadata.name, "technitium");
  assert.ok(!("authentik" in definition.spec));
  assert.ok(!("authentikFrom" in definition.spec));
  assert.deepEqual(definition.spec.access_policy.groups, ["admins"]);
  assert.ok(definition.spec.gatus.length > 0);

  // Its pod would otherwise start with a client nothing creates any more.
  for (const file of ["externalsecret.yaml", "helmrelease.yaml"]) {
    assert.doesNotMatch(readFileSync(join(dir, file), "utf8"), /^\s*(- secretKey: )?DNS_SERVER_SSO_/m, file);
  }
});
