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
import { TECHNITIUM_LOGIN_CLUSTER, withSharedTechnitiumLogin } from "./technitiumLogin.ts";
import { dnsPrimaryHostname, TECHNITIUM_ADMIN_PORT } from "./technitiumServe.ts";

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

it("creates the login on its owner only, and keeps everything else on the others", () => {
  const definition = parse(readFileSync(join(ROOT, "docker/_common/technitium/definition.yaml"), "utf8"));
  const { authentik, ...rest } = definition.spec;
  assert.ok(authentik.oauth2);
  assert.deepEqual(withSharedTechnitiumLogin(TECHNITIUM_LOGIN_CLUSTER, definition), definition);
  for (const host of ["alpha-site", "luna", "skystar"]) {
    assert.deepEqual(withSharedTechnitiumLogin(host, definition).spec, rest);
  }
  assert.deepEqual(rest.access_policy.groups, ["admins"]);

  const other = { ...definition, metadata: { name: "other" } };
  assert.equal(withSharedTechnitiumLogin("luna", other), other);
});

it("reads the owner's credentials on every host", () => {
  const env = readFileSync(join(ROOT, "docker/_common/technitium/.env"), "utf8");
  const paths = [...env.matchAll(/^DNS_SERVER_SSO_(?:AUTHORITY|CLIENT_ID|CLIENT_SECRET)="ref\+openbao:\/\/secrets\/([^#]+)#/gm)].map(match => match[1]);
  assert.equal(paths.length, 3);
  assert.ok(paths.every(path => path === "clusters/$" + "{TECHNITIUM_LOGIN_CLUSTER}/apps/$" + "{APP}/oidc"));
});
