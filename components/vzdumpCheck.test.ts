/**
 * node --test components/vzdumpCheck.test.ts
 *
 * The backup check must report a failure for every way a backup can be missing,
 * and success only for a finished, recent archive of the right guest. Runs the
 * real script against a temporary directory and a stand-in for curl.
 */

import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { chmodSync, mkdirSync, mkdtempSync, readFileSync, utimesSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { describe, it } from "node:test";
import { renderVzdumpCheck, renderVzdumpCheckScript } from "./vzdumpCheck.ts";

const base = { name: "example-dockge", vmId: 100, maxAgeDays: 8, uptimeUrl: "https://uptime.example.test", token: "proxmox-guest-backups_example-dockge" };

function run(archives: Record<string, number>, options: { missingDir?: boolean; curlExit?: number } = {}) {
  const root = mkdtempSync(join(tmpdir(), "vzdump-check-"));
  const dumpDir = join(root, "dump");
  const bin = join(root, "bin");
  mkdirSync(bin);
  if (!options.missingDir) mkdirSync(dumpDir);
  for (const [file, ageDays] of Object.entries(archives)) {
    writeFileSync(join(dumpDir, file), "x");
    const at = Date.now() / 1000 - ageDays * 86400 - 60;
    utimesSync(join(dumpDir, file), at, at);
  }
  const calls = join(root, "calls");
  writeFileSync(calls, "");
  writeFileSync(join(bin, "curl"), `#!/bin/sh\necho "$*" >> ${calls}\nexit ${options.curlExit ?? 0}\n`);
  chmodSync(join(bin, "curl"), 0o755);
  const script = join(root, "check.sh");
  writeFileSync(script, renderVzdumpCheckScript({ ...base, dumpDir }));
  const result = spawnSync("bash", [script], { encoding: "utf8", env: { ...process.env, PATH: `${bin}:${process.env.PATH}` } });
  return { status: result.status, stderr: result.stderr, report: readFileSync(calls, "utf8") };
}

describe("vzdump check script", () => {
  it("reports success for a recent backup", () => {
    const r = run({ "vzdump-lxc-100-2026_12_27-05_15_00.tar.zst": 1 });
    assert.equal(r.status, 0, r.stderr);
    assert.match(r.report, /success=true/);
    assert.match(r.report, /uptime\.example\.test\/api\/v1\/endpoints\/proxmox-guest-backups_example-dockge\/external/);
  });

  it("judges the newest backup, not the oldest", () => {
    const r = run({ "vzdump-lxc-100-a.tar.zst": 40, "vzdump-lxc-100-b.tar.zst": 7 });
    assert.match(r.report, /success=true/);
  });

  it("reports a failure once the newest backup is too old", () => {
    const r = run({ "vzdump-lxc-100-a.tar.zst": 8 });
    assert.equal(r.status, 1);
    assert.match(r.report, /success=false.*newest backup is 8 days old/);
  });

  it("reports a failure when there is no backup at all", () => {
    assert.match(run({}).report, /success=false.*no backup found/);
  });

  it("ignores half-written archives, logs and other guests", () => {
    const r = run({ "vzdump-lxc-100-a.tar.dat": 0, "vzdump-lxc-100-a.log": 0, "vzdump-lxc-1001-a.tar.zst": 0, "vzdump-lxc-101-a.tar.zst": 0 });
    assert.match(r.report, /success=false.*no backup found/);
  });

  it("reports a failure when the storage is gone", () => {
    assert.match(run({}, { missingDir: true }).report, /success=false.*backup storage cannot be read/);
  });

  it("does not fail a good backup because Gatus is away", () => {
    assert.equal(run({ "vzdump-lxc-100-a.tar.zst": 1 }, { curlExit: 7 }).status, 0);
  });
});

describe("renderVzdumpCheck", () => {
  it("renders an install script bash can parse, with a daily timer", () => {
    const { install, uninstall } = renderVzdumpCheck({ ...base, dumpDir: "/mnt/pve/store/dump" });
    for (const text of [install, uninstall]) assert.equal(spawnSync("bash", ["-n"], { input: text }).status, 0);
    assert.match(install, /OnCalendar=\*-\*-\* 09:00/);
    assert.match(install, /systemctl enable --now vzdump-check-example-dockge\.timer/);
  });

  it("refuses values that would need shell quoting", () => {
    assert.throws(() => renderVzdumpCheck({ ...base, dumpDir: "/mnt/$(id)" }), /unsupported characters/);
    assert.throws(() => renderVzdumpCheck({ ...base, name: "a b", dumpDir: "/mnt/x" }), /unsupported characters/);
  });
});
