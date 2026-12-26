/**
 * node --test components/dockgeRestartRecovery.test.ts
 *
 * What the Dockge hosts need to come back on their own when dockerd, not
 * compose, starts the containers: no depends_on, no init.sh, any order.
 * Runs the real scripts against stand-ins for tailscale and the Postgres tools.
 */

import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import { chmodSync, existsSync, mkdtempSync, readFileSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { describe, it } from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { parse } from "yaml";

const COMMON = resolve(import.meta.dirname, "../docker/_common");
const compose = (stack: string) => parse(readFileSync(join(COMMON, stack, "compose.yaml"), "utf8"));

/** A directory of fake commands, first on PATH, that log to `calls`. */
function fakeBin(commands: Record<string, string>) {
  const dir = mkdtempSync(join(tmpdir(), "dockge-restart-"));
  for (const [name, body] of Object.entries(commands)) {
    writeFileSync(join(dir, name), `#!/bin/sh\n${body}\n`);
    chmodSync(join(dir, name), 0o755);
  }
  const calls = join(dir, "calls");
  writeFileSync(calls, "");
  const env = { ...process.env, PATH: `${dir}:${process.env.PATH}`, DIR: dir, CALLS: calls };
  return { dir, env, calls: () => readFileSync(calls, "utf8") };
}

async function waitFor(condition: () => boolean, what: string) {
  for (let i = 0; i < 100; i++) {
    if (condition()) return;
    await delay(50);
  }
  assert.fail(`timed out waiting for ${what}`);
}

describe("technitium", () => {
  it("restarts whatever shares the tailscale namespace when that namespace dies", () => {
    const sharers = Object.entries<any>(compose("technitium").services).filter(([, s]) => s.network_mode === "service:tailscale");
    assert.deepEqual(sharers.map(([name]) => name).sort(), ["netbird", "technitium"]);
    for (const [name, service] of sharers) {
      assert.match(service.healthcheck.test[1], /\/sys\/class\/net\/eth0/, name);
      assert.equal(service.labels.autoheal, true, name);
    }
  });

  it("keeps outgoing connections off every fixed port in the shared namespace", () => {
    const { tailscale } = compose("technitium").services;
    const setting = tailscale.sysctls.find((s: string) => s.startsWith("net.ipv4.ip_local_reserved_ports="));
    const reserved = setting.split("=")[1].split(",");

    const netbirdEnv = readFileSync(join(COMMON, "technitium/netbird.env"), "utf8");
    const published = tailscale.ports.map((port: string) => port.split("/")[0].split(":").at(-1));
    const needed = [...published, netbirdEnv.match(/^NB_WIREGUARD_PORT="?(\d+)/m)?.[1], netbirdEnv.match(/^NB_DNS_RESOLVER_ADDRESS="?[\d.]+:(\d+)/m)?.[1]].filter(port => Number(port) >= 1024 || port === undefined);
    assert.deepEqual([...new Set(needed)].sort(), [...reserved].sort());
  });

  const entrypoint = (serveConfig: string, tailscale: string, env: Record<string, string> = {}) => {
    const bin = fakeBin({ tailscale, containerboot: 'echo containerboot >>"$CALLS"; sleep 1' });
    writeFileSync(join(bin.dir, "serve.json"), serveConfig);
    const result = spawnSync("sh", [join(COMMON, "technitium/ts-entrypoint.sh")], {
      env: { ...bin.env, TS_SERVE_CONFIG: join(bin.dir, "serve.json"), CONTAINERBOOT: join(bin.dir, "containerboot"), ADVERTISE_INTERVAL: "0.1", ...env },
      encoding: "utf8",
      timeout: 20_000,
    });
    return { ...result, calls: bin.calls() };
  };
  const config = '{"Services":{"svc:dns-primary":{"TCP":{"53":{"TCPForward":"127.0.0.1:53"}}}}}';

  it("advertises only after containerboot has loaded the service", () => {
    // The service is absent from the first two status calls.
    const { calls, stdout } = entrypoint(
      config,
      `echo "$*" >>"$CALLS"
       [ "$2" = status ] || exit 0
       [ "$(grep -c status "$CALLS")" -gt 2 ] && echo '"svc:dns-primary": {}' || echo '{}'`,
    );
    assert.match(calls, /containerboot/);
    assert.equal(calls.match(/serve status/g)?.length, 3);
    assert.equal(calls.match(/serve advertise svc:dns-primary/g)?.length, 1);
    assert.match(stdout, /advertised svc:dns-primary/);
  });

  it("does nothing on a host that serves no service", () => {
    const { calls } = entrypoint("{}\n", 'echo "$*" >>"$CALLS"');
    assert.equal(calls.trim(), "containerboot");
  });

  it("gives up loudly, without stopping containerboot", () => {
    const { calls, stderr, status } = entrypoint(config, "exit 1", { ADVERTISE_TRIES: "2" });
    assert.match(stderr, /ERROR: gave up advertising svc:dns-primary/);
    assert.match(calls, /containerboot/);
    assert.equal(status, 0);
  });
});

describe("traefik", () => {
  it("restarts every service", () => {
    for (const [name, service] of Object.entries<any>(compose("traefik").services)) {
      assert.equal(service.restart, "unless-stopped", name);
    }
  });
});

describe("postgres backup.sh", () => {
  const run = async (pgIsReady: string, dump: string, limit: string) => {
    const bin = fakeBin({
      pg_isready: `echo ready >>"$CALLS"; ${pgIsReady}`,
      pg_dumpall: `echo dumpall >>"$CALLS"; ${dump}`,
      psql: dump,
      // Skip the waits, but stop the loop at the sleep between cycles.
      sleep: '[ "$1" = 5 ] || exec /bin/sleep 30',
    });
    const child = spawn("sh", [join(COMMON, "postgres/backup.sh")], {
      env: { ...bin.env, POSTGRES_DUMP_DIR: bin.dir, POSTGRES_DUMP_WAIT_SECONDS: limit, POSTGRES_DUMP_UPTIME_URL: "" },
      stdio: "ignore",
      detached: true,
    });
    const lastRun = join(bin.dir, ".last-run");
    try {
      await waitFor(() => existsSync(lastRun) && readFileSync(lastRun, "utf8").endsWith("\n"), "a finished cycle");
    } finally {
      if (child.pid) process.kill(-child.pid, "SIGKILL");
    }
    return { result: readFileSync(lastRun, "utf8"), calls: bin.calls().trim().split("\n") };
  };

  it("waits for the server before the first dump", async () => {
    const { result, calls } = await run('[ "$(grep -c ready "$CALLS")" -gt 3 ]', "exit 0", "600");
    assert.deepEqual(calls, ["ready", "ready", "ready", "ready", "dumpall"]);
    assert.match(result, / ok /);
  });

  it("still records a failure when the server never comes up", async () => {
    const { result, calls } = await run("exit 2", "exit 1", "10");
    assert.deepEqual(calls, ["ready", "ready", "ready", "dumpall"]);
    assert.match(result, / failed /);
  });

  // Every sleep is logged and returns at once, except the long one between
  // cycles, where the loop is stopped.
  const cycle = async (commands: Record<string, string>, env: Record<string, string>) => {
    const bin = fakeBin({
      pg_isready: 'echo ready >>"$CALLS"',
      psql: "exit 0",
      sleep: 'echo "sleep $1" >>"$CALLS"; [ "$1" = 86400 ] && exec /bin/sleep 30; exit 0',
      ...commands,
    });
    const child = spawn("sh", [join(COMMON, "postgres/backup.sh")], {
      env: { ...bin.env, POSTGRES_DUMP_DIR: bin.dir, POSTGRES_DUMP_UPTIME_URL: "", ...env },
      stdio: "ignore",
      detached: true,
    });
    try {
      await waitFor(() => bin.calls().includes("sleep 86400"), "the sleep between cycles");
    } finally {
      if (child.pid) process.kill(-child.pid, "SIGKILL");
    }
    const calls = bin.calls().trim().split("\n");
    return { result: readFileSync(join(bin.dir, ".last-run"), "utf8"), calls: calls.map(c => (c.startsWith("wget") ? `wget ${c.match(/success=\w+/)?.[0]}` : c)) };
  };

  it("tries a failed cycle again before the long sleep", async () => {
    const { result, calls } = await cycle({ pg_dumpall: 'echo dumpall >>"$CALLS"; [ "$(grep -c dumpall "$CALLS")" -gt 1 ]' }, {});
    assert.deepEqual(calls, ["ready", "dumpall", "sleep 900", "ready", "dumpall", "sleep 86400"]);
    assert.match(result, / ok /);
  });

  it("reports a failure once, after the last attempt, and retries the push", async () => {
    const { result, calls } = await cycle(
      {
        pg_dumpall: 'echo dumpall >>"$CALLS"; exit 1',
        psql: "exit 1",
        wget: 'echo "wget $*" >>"$CALLS"; [ "$(grep -c wget "$CALLS")" -gt 2 ]',
      },
      { POSTGRES_DUMP_ATTEMPTS: "2", POSTGRES_DUMP_UPTIME_URL: "https://uptime.invalid", POSTGRES_DUMP_UPTIME_TOKEN: "token" },
    );
    assert.deepEqual(calls, ["ready", "dumpall", "sleep 900", "ready", "dumpall", "wget success=false", "sleep 10", "wget success=false", "sleep 30", "wget success=false", "sleep 86400"]);
    assert.match(result, / failed /);
  });
});
