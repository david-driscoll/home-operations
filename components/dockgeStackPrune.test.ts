/**
 * node --test components/dockgeStackPrune.test.ts
 *
 * Runs the real prune script against a stand-in for docker.
 */

import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { chmodSync, existsSync, mkdtempSync, readFileSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { describe, it } from "node:test";
import { pruneRemovedStacksScript } from "./dockgeStackPrune.ts";

/** A host: a record file, and a `docker` that logs what it was asked to do. */
function host() {
  const dir = mkdtempSync(join(tmpdir(), "dockge-prune-"));
  const calls = join(dir, "calls");
  const record = join(dir, "stacks", ".record");
  // Every project has one container and one network, both named after it.
  writeFileSync(
    join(dir, "docker"),
    `#!/bin/sh
echo "$*" >> '${calls}'
for last; do :; done
project=\${last##*=}
case "$1 $2" in
  "ps -aq") echo "ctr-$project" ;;
  "network ls") echo "net-$project" ;;
  "rm -f") [ -z "\${FAIL_RM:-}" ] || exit 1 ;;
esac
`,
  );
  chmodSync(join(dir, "docker"), 0o755);

  return {
    record: () => readFileSync(record, "utf8").trim().split("\n"),
    hasRecord: () => existsSync(record),
    apply(stacks: string[], env: Record<string, string> = {}) {
      writeFileSync(calls, "");
      const result = spawnSync("sh", ["-c", pruneRemovedStacksScript(record, stacks)], {
        env: { ...process.env, PATH: `${dir}:${process.env.PATH}`, ...env },
        encoding: "utf8",
      });
      const removals = readFileSync(calls, "utf8")
        .split("\n")
        .filter(line => /^(rm|network rm) /.test(line));
      return { status: result.status, removals };
    },
  };
}

describe("pruneRemovedStacksScript", () => {
  it("removes nothing on the first apply, even with no record to compare against", () => {
    const h = host();
    assert.deepEqual(h.apply(["uhf", "traefik"]), { status: 0, removals: [] });
    assert.deepEqual(h.record(), ["traefik", "uhf"]);
  });

  it("removes nothing when the same stacks are applied again", () => {
    const h = host();
    h.apply(["uhf", "traefik"]);
    assert.deepEqual(h.apply(["traefik", "uhf"]), { status: 0, removals: [] });
  });

  it("removes only the project that left the program", () => {
    const h = host();
    h.apply(["uhf", "uhf-extra", "traefik"]);
    assert.deepEqual(h.apply(["uhf-extra", "traefik"]), { status: 0, removals: ["rm -f ctr-uhf", "network rm net-uhf"] });
    assert.deepEqual(h.record(), ["traefik", "uhf-extra"]);
    assert.deepEqual(h.apply(["uhf-extra", "traefik"]).removals, []);
  });

  it("keeps the record when a removal fails, so the next apply retries it", () => {
    const h = host();
    h.apply(["uhf", "traefik"]);
    assert.notEqual(h.apply(["traefik"], { FAIL_RM: "1" }).status, 0);
    assert.deepEqual(h.record(), ["traefik", "uhf"]);
    assert.deepEqual(h.apply(["traefik"]).removals, ["rm -f ctr-uhf", "network rm net-uhf"]);
  });

  it("refuses an empty list instead of removing every stack", () => {
    const h = host();
    h.apply(["uhf", "traefik"]);
    const result = h.apply([]);
    assert.notEqual(result.status, 0);
    assert.deepEqual(result.removals, []);
    assert.deepEqual(h.record(), ["traefik", "uhf"]);
  });

  it("rejects a directory name that Compose would rewrite", () => {
    assert.throws(() => pruneRemovedStacksScript("/tmp/record", ["my.stack"]), /my\.stack/);
  });

  it("writes the same script whatever order the stacks are listed in", () => {
    assert.equal(pruneRemovedStacksScript("/r", ["b", "a"]), pruneRemovedStacksScript("/r", ["a", "b"]));
  });
});
