/**
 * node --test components/TalosVm.test.ts
 *
 * The CPU list a TalosVm is pinned to goes straight into `qm set --affinity`,
 * so it must be a list Proxmox understands, and nothing else.
 */

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { parseCpuList } from "./TalosVm.ts";

describe("parseCpuList", () => {
  it("expands ranges and single CPUs, sorted", () => {
    assert.deepEqual(parseCpuList("12-15,28-31"), [12, 13, 14, 15, 28, 29, 30, 31]);
    assert.deepEqual(parseCpuList("0,5,8-11"), [0, 5, 8, 9, 10, 11]);
    assert.equal(parseCpuList("16-27,0-11").length, 24);
  });

  it("counts a CPU named twice once", () => {
    assert.deepEqual(parseCpuList("3,1-3"), [1, 2, 3]);
  });

  it("rejects anything that is not a CPU list", () => {
    for (const bad of ["", "a", "1-", "-3", "15-12", "1;reboot", "1 2", "1, 2", "1,,2"]) {
      assert.throws(() => parseCpuList(bad), /CPU list/, bad);
    }
  });
});
