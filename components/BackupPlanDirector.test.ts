// node --test components/BackupPlanDirector.test.ts
//
// The plan schedule every backrest plan gets. The director itself writes over
// SSH and is exercised by the stacks that construct it, not here.

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { BACKREST_PLAN_SCHEDULE } from "./BackupPlanDirector.ts";

describe("BACKREST_PLAN_SCHEDULE", () => {
  // A fixed 01:00 cron, not maxFrequencyDays, so slow nights do not walk the
  // start time around the clock. And resolved against the last run, not
  // CLOCK_LOCAL's "now": a host that stalls or reboots across 01:00 would
  // otherwise re-queue its plans for the next night. Against the last run an
  // overdue night is already due, and runs at once.
  it("runs at 01:00, and catches up a missed night", () => {
    assert.deepEqual(BACKREST_PLAN_SCHEDULE, { cron: "0 1 * * *", clock: "CLOCK_LAST_RUN_TIME" });
  });
});
