/**
 * node --test components/technitiumServe.test.ts
 *
 * The serve config is read by containerboot, which exits on bad JSON or on a
 * port changing serve type, and which skips an empty file. So: always valid
 * JSON, never empty, and 53443 is HTTPS whenever the service is present.
 */

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { dnsPrimaryHostname, technitiumServeConfig } from "./technitiumServe.ts";

const TAILNET = "example-tailnet.ts.net";

describe("technitiumServeConfig", () => {
  it("gives every host that is not primary an empty object, never an empty file", () => {
    const rendered = technitiumServeConfig(false, TAILNET);
    assert.equal(rendered.trim(), "{}");
    assert.deepEqual(JSON.parse(rendered), {});
  });

  it("serves 53 as a TCP forward and 53443 as HTTPS on the primary", () => {
    const parsed = JSON.parse(technitiumServeConfig(true, TAILNET));
    assert.deepEqual(Object.keys(parsed), ["Services"]);
    const service = parsed.Services["svc:dns-primary"];
    assert.deepEqual(service.TCP, {
      "53": { TCPForward: "127.0.0.1:53" },
      "53443": { HTTPS: true },
    });
    assert.deepEqual(service.Web, {
      [`dns-primary.${TAILNET}:53443`]: { Handlers: { "/": { Proxy: "https+insecure://127.0.0.1:53443" } } },
    });
  });

  it("refuses to render a handler with no tailnet name", () => {
    assert.throws(() => technitiumServeConfig(true, ""), /tailnet name is empty/);
  });

  it("names the VIP after the service", () => {
    assert.equal(dnsPrimaryHostname(TAILNET), `dns-primary.${TAILNET}`);
  });
});
