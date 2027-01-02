// node --test components/BackupPlanDirector.test.ts
//
// The plan schedule every backrest plan gets, and the inventory list the backup
// alerts read. The director itself writes over SSH and is exercised by the
// stacks that construct it, not here.

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import * as yaml from "yaml";
import { BACKREST_PLAN_SCHEDULE, renderBackrestPlanRules } from "./BackupPlanDirector.ts";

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

describe("renderBackrestPlanRules", () => {
  it("records one series per plan, in a stable order", () => {
    assert.deepEqual(yaml.parse(renderBackrestPlanRules(["b", "a"])), {
      groups: [
        {
          name: "backrest-plans",
          rules: [
            { record: "backrest_plan_configured", expr: "vector(1)", labels: { plan_id: "a" } },
            { record: "backrest_plan_configured", expr: "vector(1)", labels: { plan_id: "b" } },
          ],
        },
      ],
    });
  });

  it("stays a valid rules file with no plans", () => {
    assert.deepEqual(yaml.parse(renderBackrestPlanRules([])), { groups: [] });
  });
});
