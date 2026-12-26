/**
 * node --test stacks/unifi-network/peer-relays.test.ts
 *
 * The addresses the AT&T drop rules leave reachable. Documentation ranges only
 * (RFC 5737, RFC 3849): one stands in for the Home IPv4 range, which the stack passes in.
 */

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { homePeerRelayAddresses, isGlobalUnicastIpv6, parseEndpoint } from "./peer-relays.ts";

const RELAY = "tag:peer-relay";
const HOME = ["198.51.100.0/24"];

describe("parseEndpoint", () => {
  it("splits IPv4 and bracketed IPv6 endpoints", () => {
    assert.deepEqual(parseEndpoint("192.0.2.7:41641"), { ip: "192.0.2.7", port: 41641 });
    assert.deepEqual(parseEndpoint("[2001:db8::7]:41641"), { ip: "2001:db8::7", port: 41641 });
  });
});

describe("isGlobalUnicastIpv6", () => {
  it("accepts 2000::/3 and nothing else", () => {
    assert.equal(isGlobalUnicastIpv6("2001:db8::1"), true);
    assert.equal(isGlobalUnicastIpv6("3fff::1"), true);
    assert.equal(isGlobalUnicastIpv6("fd00::1"), false);
    assert.equal(isGlobalUnicastIpv6("fe80::1"), false);
    assert.equal(isGlobalUnicastIpv6("::1"), false);
    assert.equal(isGlobalUnicastIpv6("192.0.2.1"), false);
  });
});

describe("homePeerRelayAddresses", () => {
  it("takes a home relay's Home IPv4 and global IPv6 endpoints, not its ULA, link-local or public IPv4", () => {
    const result = homePeerRelayAddresses(
      [
        {
          tags: [RELAY],
          clientConnectivity: {
            endpoints: ["198.51.100.15:41641", "192.0.2.9:41641", "[2001:db8:1::5]:41641", "[2001:db8:1::5]:3478", "[fd00::5]:41641", "[fe80::5]:41641"],
          },
        },
      ],
      RELAY,
      HOME,
    );
    assert.deepEqual(result, { ipv4: ["198.51.100.15"], ipv6: ["2001:db8:1::5"] });
  });

  it("ignores a relay with no Home IPv4 endpoint, in both families", () => {
    const result = homePeerRelayAddresses([{ tags: [RELAY], clientConnectivity: { endpoints: ["192.0.2.9:41641", "[2001:db8:2::9]:41641"] } }], RELAY, HOME);
    assert.deepEqual(result, { ipv4: [], ipv6: [] });
  });

  it("ignores untagged devices on Home", () => {
    const result = homePeerRelayAddresses([{ tags: ["tag:other"], clientConnectivity: { endpoints: ["198.51.100.16:41641", "[2001:db8:1::6]:41641"] } }], RELAY, HOME);
    assert.deepEqual(result, { ipv4: [], ipv6: [] });
  });

  it("returns no IPv6 when the home relays report none, so the rule keeps plain Internal", () => {
    const result = homePeerRelayAddresses([{ tags: [RELAY], clientConnectivity: { endpoints: ["198.51.100.17:41641", "192.0.2.7:41641"] } }, { tags: [RELAY], clientConnectivity: {} }, { tags: [RELAY] }], RELAY, HOME);
    assert.deepEqual(result, { ipv4: ["198.51.100.17"], ipv6: [] });
  });

  it("deduplicates and sorts across relays", () => {
    const result = homePeerRelayAddresses(
      [
        { tags: [RELAY], clientConnectivity: { endpoints: ["198.51.100.21:41641", "198.51.100.21:41642", "[2001:DB8:1::B]:41641"] } },
        { tags: [RELAY], clientConnectivity: { endpoints: ["198.51.100.11:41641", "[2001:db8:1::a]:41641", "[2001:db8:1::b]:41641"] } },
      ],
      RELAY,
      HOME,
    );
    assert.deepEqual(result, { ipv4: ["198.51.100.11", "198.51.100.21"], ipv6: ["2001:db8:1::a", "2001:db8:1::b"] });
  });
});
