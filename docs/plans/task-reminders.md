# Task reminders: Siri, Donetick and the calendar as one system

**Status:** design agreed 2026-12-27 ([ADR 0008](../adr/0008-tasks-in-donetick-phone-via-nextcloud-list.md)).
Build steps 2 to 5 (§6) are deployed: every dated Donetick task has a task event, and both
Reminders lists (the owner's capture list and the shared House Tasks list) are kept in step with
Donetick both ways. Step 6 is partly done and step 7 is not started. Of the phone checks in §5
only the first was run up front; David chose on 2026-12-27 to skip the rest, so build steps 3 and 4
each end by confirming the one they depend on. Check 3 is still open. Owner: David.

**Goal:** a reminder spoken to Siri lands beside the tasks in Donetick, can be completed from
either place, and is put in front of the owner on the calendar outside work hours until it is done.

**In one line:** Donetick holds every task. The iPhone's default Reminders list is a Nextcloud
list. A small service keeps the two in step and maintains one calendar event per active task,
rolling it through the day.

Terms in **bold** are defined in [`GLOSSARY.md`](../../GLOSSARY.md) under "Tasks and reminders".

## 1. What was decided

Every row was answered by David on 2026-12-27.

| Question | Decision |
| --- | --- |
| Where is a task completed? | Either place: iPhone Reminders or Donetick. |
| Source of truth | Donetick. A reminder deleted on the phone comes back; tasks are removed only in Donetick. |
| How a Siri reminder arrives | The owner's Nextcloud task list is the iPhone's Default List. |
| Tasks with no date | A dated task is an **active task**; an undated one is a **backlog task** and stays in Donetick only. A **capture** with no date is stamped with the day it was captured. Clearing the date in Donetick parks it. |
| What the phone shows | Active tasks only, in one list. |
| House Tasks | Its items move into Donetick as **house tasks**. The shared Nextcloud list stays as a two-way mirror and shows every open house task, backlog included. |
| Repeats | Donetick owns them. A repeat set on the phone becomes a Donetick schedule; the phone shows the next occurrence only. A pattern Donetick cannot express becomes a one-off with the pattern noted in its description. |
| On the calendar | One **task event** per active task, in its own calendar. The task's due date is never rewritten to move it. |
| Timed tasks | Shown at their own time. Once that time passes and the task is still open, it rolls like the rest. |
| Future tasks | Shown ahead of time on their due date: a timed task at its time, an untimed one at 7:00 AM. |
| **Work hours** | 8:30 AM to 5:30 PM on a **workday**: Home Assistant's workday sensor (public holidays excluded) plus a **day off** switch. |
| Between slots | The task event follows the clock, moving every 30 minutes while the owner is free. |
| Alerts | One per task per **window**, at the window's start. The half-hour moves are silent. A timed task's own alert comes from Reminders; its event is silent at that moment. |
| Completed tasks | The task event is removed. |
| Tapping a task event | A link opens the task in Donetick. |
| Old pieces | The "DoneTick" calendar subscription and the n8n workflow "Donetick to Nextcloud Tasks Sync" (with its Nextcloud app password) are removed once this works. The workflow was thought to be dormant; step 6 found it active. |
| Engine | A single-file .NET service in the cluster, in the shape of `kubernetes/apps/equestria/media/leaving-soon/`. |

Scope is the owner plus the house tasks. Other family members get nothing new beyond the House
Tasks list they already have. Location-based reminders are out of scope: they stay in an iCloud
list this system never reads.

## 2. How a task moves through a day

A task event is 30 minutes long. "Alert" means the event carries an alarm at its start time.

| Moment | Workday | Any other day |
| --- | --- | --- |
| 7:00 AM | Every **current task** is at 7:00 with an alert. | Same. |
| 7:30, 8:00 | Still open: moved to the current half hour, silent. | Same, every half hour until 9:30 PM. |
| 8:30 AM | Still open: moved to 5:30 PM with an alert. Nothing moves during work hours. | Not applicable. |
| 5:30 PM | Alert fires. Then every half hour until 9:30 PM, silent. | Not applicable. |
| 10:00 PM | Still open: moved to 7:00 AM tomorrow with an alert. | Same. |

Cases the table does not show:

- **A timed task** sits at its own time with no alarm on the event (Reminders alerts for it), work
  hours or not. Once that time has passed it becomes a current task: in a window it joins the
  current half hour, during work hours it moves to 5:30 PM with an alert.
- **A capture made inside a window** appears at the current half hour with no alert (the owner
  just created it) and rolls from there. A capture made during work hours goes to 5:30 PM with an
  alert.
- **An overdue task** behaves exactly like one due today. Its due date stays what it was, so
  Donetick and Reminders both show it as overdue.
- **If Home Assistant cannot be reached**, the service falls back to plain Monday to Friday.

Placement always happens ahead of the alert: 8:30 AM for the evening, 10:00 PM for the next
morning. The phone therefore has hours to fetch the event and schedule the alert locally, which
matters because it only fetches (§4, risk 1).

## 3. Design

```mermaid
flowchart LR
  Siri[Siri / Reminders app] -->|CalDAV| Cap[Nextcloud: capture list]
  Fam[Family phones] -->|CalDAV| House[Nextcloud: House Tasks list]
  Cap <--> Svc[task sync service]
  House <--> Svc
  Svc <-->|API token| DT[(Donetick: every task)]
  Svc -->|writes and moves| Ev[Nextcloud: task events calendar]
  HA[Home Assistant: workday, day off] --> Svc
  Ev -->|CalDAV| Cal[iPhone Calendar]
```

**Donetick** (`kubernetes/apps/equestria/home/donetick/`, v0.1.91, one user, one circle).

- The service uses an API token against `/api/v1`. Since v0.1.90 a token reaches the full task
  routes there (create and edit with schedule, labels and priority; complete; skip; due date;
  archive). The older `/eapi/v1` takes only name, description and due date and is marked for
  removal in the source. Step 4 uses it for one call all the same, renaming a task or changing
  its notes: the `/api/v1` edit route replaces the whole task and clears every field left out of
  the request (assignees, repeat details, notifications, points, the project).
- A house task is a task in the Donetick project named "House Tasks" (made 2026-12-28; all seven
  existing chores are in it). The service finds the project by name.
- There is no "changed since" route for tokens (`/api/v1/sync/changes` needs a browser session),
  so the service polls the task list and compares `updatedAt` / `syncVersion`.
- Donetick's webhook (`task.created`, `task.completed`, `task.skipped`) is used only to trigger an
  early poll. It has no retries and no update or delete event, so polling stays authoritative.
- A date-only due date is stored as 23:59:59 local. The service treats that as untimed.
- No token exists yet: none in git, none in OpenBao, and the `api_tokens` table is empty.

**Nextcloud** (`kubernetes/apps/equestria/home/nextcloud/`, 35.0.4, Tasks 0.18.1).

- Capture list: david's existing "My Tasks" list (empty today).
- House Tasks: the `shared` user's list, read-write to the `family` group. 16 items on
  2026-12-27, 4 with a due date, 3 repeating. On 2026-12-28 David ticked every item and made the
  chores again in Donetick, so nothing was left to move (step 5 in §6).
- Task events: a new calendar on david's account. No name is chosen yet; it must not be confused
  with the "My Tasks" list on the phone.
- Changes are read with the CalDAV `sync-collection` report. Nextcloud's `webhook_listeners`
  calendar-object events can shorten the delay but arrive through a background job (about 5
  minutes on default cron), so they are a nudge, not the mechanism.

**The service** (new, single-file .NET, next to Donetick in `equestria/home`).

- The window rules in §2 are pure functions of (now, task, workday, day off) and get unit tests.
- It was going to keep a small table mapping Donetick task id, reminder UID and task event UID.
  Step 4 needs none: a task's reminder and its event are both the file `task-<id>.ics`, and a
  phone cannot rename a file. See step 4 in §6.
- Sync rules:
  - A reminder that is not a `task-<id>.ics` file is a capture: create the task, stamp today's
    date if it has none, then replace the reminder with the task's own. A repeat rule is not
    converted yet; it is noted on the task.
  - Active tasks that are not house tasks mirror to the capture list. A task that loses its date
    leaves the phone. House tasks mirror to House Tasks, dated or not, and nowhere else.
  - Completion flows both ways. For a repeating task Donetick advances the due date and the
    reminder is reopened with the new date.
  - Title, notes and due date flow both ways; the later edit wins and Donetick wins a tie.
  - A reminder deleted on the phone is written back. A task archived or deleted in Donetick
    removes its reminder and its task event.

**Home Assistant.** The service reads `binary_sensor.workday_sensor` and `input_boolean.day_off`
over the API. There is no Donetick integration in Home Assistant today and this design does not
add one.

- The workday sensor excludes North Carolina **state** holidays, not only federal ones: Good
  Friday, Veterans Day, the day after Thanksgiving and three days at Christmas are all
  non-workdays to it. Monday 2026-12-28 is one. A state holiday the owner works behaves like a
  weekend, and nothing overrides that today.
- `input_boolean.vacation_mode` already exists and is a different thing: presence automations
  switch it when the house is empty. Whether it should also count as a day off is undecided.

**On the phone** (by hand, once).

- Turn on Reminders for the Nextcloud account and set its list as the Default List.
- Keep one iCloud list for location-based reminders.
- Set the calendar account to fetch every 15 minutes.
- Decide the Calendar app's "Scheduled Reminders" switch. It is all or nothing; if Nextcloud
  reminders show there, every dated task appears twice and the switch should be off.
- Decide the Reminders "Today Notification". A date-only reminder otherwise notifies at 9:00 AM,
  which is inside work hours.

### Task links that open the app

Added 2026-12-31 (ADR 0008, addendum). A task event and a reminder link to task-sync's own
`/open/{id}` page: an iPhone gets a page that opens the Donetick app, any other device is
redirected to Donetick's web page. `TASK_LINK_URL` turns it on. The route serves `/open/` only,
to the same private networks as Donetick. task-sync and Donetick are both down from 01:00 to
07:00 Eastern, so the link does not work then.

Still to check on the phone:

- Whether tapping the link in Calendar and in Reminders opens the app, and what iOS asks first.
- Whether **Open on the web** works when the app is not opened.
- Whether rewriting the existing reminders made any phone alert again.

## 4. Risks

1. **The phone fetches; nothing is pushed.** Apple's push is for iCloud only. A task event that
   moves every half hour can look one fetch interval stale. A Nextcloud forum thread (2023 to
   2024, unresolved) reports iOS not picking up server-side changes at all; check 2 in §5 tests
   this directly. If it fails, the whole capture path needs rethinking.
2. **Location reminders on a Nextcloud list are unconfirmed.** If "remind me when I get home"
   lands in the default list and silently loses its location, the owner must name the iCloud list
   when asking Siri.
3. **Many open tasks make an unreadable calendar.** Ten task events in one half-hour slot render
   as ten thin columns on a phone. Accepted for now; the backlog rule is what keeps the count down.
4. **Donetick is pre-1.0.** Token scopes arrived three weeks before this was written. Pin the
   version and re-read the release notes on each bump.
5. **A missed alert is silent.** If the service is down at 8:30 AM the evening alerts are never
   placed. It needs a Gatus heartbeat or equivalent.

## 5. Phone checks before building

Each is a few minutes with the phone and the Nextcloud web UI. Checks 2 and 3 can stop the design.

| # | Check | Pass |
| --- | --- | --- |
| 1 | Set the Nextcloud list as Default List; say "Hey Siri, remind me to test one". | The item is in Nextcloud within a minute or two. |
| 2 | Add, rename and complete an item in the Nextcloud Tasks web app. | The phone shows each change within its fetch interval, without opening Reminders first. |
| 3 | Create an event with an alarm in a Nextcloud calendar from the web, a few minutes ahead. Then move it later with no alarm; then again with one. | The phone alerts for the first, stays silent for the second, alerts for the third. |
| 4 | "Remind me when I get home to test four", with and without naming the iCloud list. | Know where each lands and whether the location survives. |
| 5 | "Remind me every Monday to test five". | Read the repeat rule Nextcloud received; then strip it server-side and confirm the phone accepts that. |
| 6 | Give a reminder a date from the server; give another a date and time. | The phone shows both; note when, if ever, it notifies for the date-only one. |
| 7 | Turn on "Scheduled Reminders" in Calendar. | Know whether Nextcloud reminders appear there. |

### Results

1. **Pass, 2026-12-27 7:25 PM Eastern** (iOS 27.2.1). The capture was in "My Tasks" on Nextcloud
   about a minute after it was spoken. The phone wrote a bare task: title and open status, no due
   date and no alarm. Siri titled it "Test" although "test one" was said.
2. **Not run.** Skipped by David on 2026-12-27. Still one of the two checks that can stop the
   design; build step 4 confirms it.
3. **Not run.** Skipped by David on 2026-12-27. The other check that can stop the design; build
   step 3 confirms it.
4. to 7. **Not run.** Skipped by David on 2026-12-27. None of them blocks the build: 4 decides how
   to phrase a location reminder to Siri, 5 and 6 shape the capture rules in build step 4, and 7
   decides one switch on the phone.

   Seen since, without running the checks: on 2026-12-28 David added three reminders to "My
   Tasks" by hand. Two had no date and arrived as bare tasks like check 1. The third had a date
   and time, and the phone wrote `DTSTART` and `DUE` in local time with a `TZID`, plus an alarm
   at the same instant as an absolute UTC trigger. That is half of check 6 (what the phone
   writes); what it shows for a date the server sets is still unknown, and so is the repeat rule
   of check 5.

## 6. Build order

Each step is useful on its own and can ship as its own PR.

1. Phone checks (§5). Check 1 passed; the rest were skipped and are picked up in steps 3 and 4.
2. Credentials for the service, which is named `task-sync`. State on 2026-12-27:

   | Credential | State | Where |
   | --- | --- | --- |
   | Home Assistant token | Reused, nothing new | `clusters/equestria/apps/home-assistant/eris-credentials`, property `apikey`: the one token ha-mcp and toolport already share, so a rotation reaches every consumer |
   | Day-off helper | Created | `input_boolean.day_off` ("Day off"), made in the UI store; the older helpers are YAML |
   | Donetick API token | Made 2026-12-27 | `clusters/equestria/apps/task-sync/donetick`, property `token` |
   | Nextcloud app password | Made 2026-12-27 | `clusters/equestria/apps/task-sync/nextcloud`, properties `username` and `password` |

   - The Donetick token is named "OpenBao" in Donetick's settings and **expires 2030-03-28**. The
     service needs `chores:read`, `chores:write`, `chores:execute`, `chores:history:write` (to
     reopen a task unticked on the phone), `labels:read`, `labels:write`, `circle:read` and
     `profile:read`, and since step 4 `projects:read` to find the House Tasks project. The token
     has all of those and more, including `chores:delete`; the service never deletes a task, so
     that scope is unused rather than needed.
   - The Nextcloud app password is david's, named "OpenBao" under Settings › Security › Devices &
     sessions. david reaches all three collections: the capture list and the task events calendar
     are his, and House Tasks is shared read-write to the `family` group.
   - Both documents exist in OpenBao under the `clusters/*` prefix the external-secrets role
     already reads. Their property names were not read back; the ExternalSecret in step 3 fails
     visibly if one is missing or misnamed.
   - Neither is bootstrap material: both can be minted again, so `bootstrap/INVENTORY.md` is
     unchanged.
3. The service with the window rules and their tests, running one way: Donetick tasks to task
   events. This alone gives the calendar behaviour for tasks created in Donetick. Before moving
   on, confirm check 3 on the phone with real task events: the window-start alert fires and the
   half-hour moves are silent.

   Built 2026-12-27 at `kubernetes/apps/equestria/home/task-sync/`: one file, `resources/App.cs`,
   run by the .NET SDK image the way `media/leaving-soon` is.

   - **Every minute** it reads the active tasks from Donetick and the workday from Home Assistant,
     works out where each task event belongs, and writes only the events that differ. It reads
     both before it writes anything, so a Donetick outage leaves the calendar as it was instead of
     emptying it. It only reads Donetick in this step.
   - **Its calendar** is `task-events` ("Task Events") under david, made on first run. Each event
     is `task-<id>.ics`; the service deletes only files of that name, so anything else put in
     that calendar by hand is left alone.
   - **The alert** is on the event only when it sits at a window start (7:00, or 17:30 on a
     workday) or on a future task's due day. A task dated or edited after the window began gets
     no alert until the next window, so setting a date at 19:10 does not buzz at once.
   - **If Home Assistant cannot be reached** it treats Monday to Friday as workdays and says so
     in `/status` (`workdaySource`). Day off is `input_boolean.day_off` only;
     `DAY_OFF_ENTITIES` takes a comma-separated list if `vacation_mode` should count too.
   - **It sleeps 01:00 to 07:00** with the rest of the cluster (it is not excluded from the
     downscaler), as Donetick and Nextcloud do. Nothing is lost: the 7:00 events and their alerts
     are written at 22:00 the night before, so the phone has all night to fetch them.
   - **The rules carry their own tests.** The service runs 54 checks on the window rules and the
     event text at every start and refuses to run if one fails, so a bad edit to the rules shows
     as a crash-looping pod rather than as wrong events.

   Checked before deploy: the 54 checks pass; against a local stand-in for the three services it
   made the calendar, wrote one event per active task, rewrote nothing on later runs, and removed
   the event of a task that went away.

   Deployed 2026-12-27, 9:32 PM Eastern:

   | Check | Result |
   | --- | --- |
   | Credentials reach the pod | Pass. The ExternalSecret synced, so `token`, `username` and `password` are the right property names |
   | The service starts | Pass. 54 checks passed at start |
   | Calendar on the real Nextcloud | Pass. "Task Events" (`task-events`, events only) exists under david, made by the service through the app password and the Host header |
   | Donetick and Home Assistant reads | No error and no fallback in the log. Not yet shown by a written event |
   | An event on the real Nextcloud | Not run. All 8 tasks in Donetick were undated, so there was nothing to write |
   | Check 3 on the phone | Not run. Needs a dated task and a window start |

   On 2026-12-28 (a state holiday, so not a workday) David dated four tasks in Donetick:

   | Check | Result |
   | --- | --- |
   | An event on the real Nextcloud | Pass. Each event was written within a minute of the edit: a timed task at its own time (9:00 PM) with no alert, three future tasks at 7:00 AM on their due day with an alert |
   | Events reach the phone | Pass. David saw them in the Calendar app, and Nextcloud's log shows the phone fetching `task-events` |
   | Waking at 7:00 | One tick failed at 7:01 AM with a 30-second timeout while Donetick was still starting; the next one worked. No other warning or error up to midday |
   | Check 3 on the phone | Not run. First chance is 7:00 AM on Tuesday 2026-12-29 |

   Step 4 was started before check 3 was confirmed, at David's request.
4. Two-way sync with the capture list. Siri capture works from here. Before moving on, confirm
   check 2: a task dated in Donetick reaches the phone while it is locked. Read what the phone
   writes for a repeating and a dated capture (checks 5 and 6) before fixing those rules.

   Written 2026-12-28 in the same file, `resources/App.cs`. It is off unless `CAPTURE_LIST_URI`
   is set, and the HelmRelease sets it to david's "My Tasks".

   - **A capture becomes a task, then is replaced.** A reminder the phone made is turned into a
     one-off Donetick task assigned to the token's owner. A reminder with no date gets the day it
     is picked up. Then the service writes the task's own reminder, `task-<id>.ics`, and deletes
     the phone's entry. On the phone this looks like the reminder gaining a date and a link.
   - **No mapping table.** The file name is the link between a reminder and its task, as it
     already is for task events. Nothing is stored in the service, so a restart loses nothing.
   - **Guards on capture.** A reminder is left alone for two minutes after its last change (the
     phone may still be saving it), and so is one that is already ticked or has no title. At most
     five captures are taken per run.
   - **Who wins.** Each reminder the service writes carries a fingerprint of its title, notes and
     date. If the fingerprint still fits, the phone did not edit it and Donetick's version goes
     out. Otherwise the later change wins, and Donetick wins a tie. If a phone ever drops the
     fingerprint, the rule falls back to "later change wins" alone; tested.
   - **Ticking.** A tick completes the task only if the reminder shows the task's current due
     date and was changed after the task was. For a repeating task Donetick then advances the
     date and the reminder is reopened with it. A stale ticked copy arriving later does not
     complete the next occurrence; tested.
   - **Deleting a reminder** on the phone does nothing to the task, and the reminder is written
     back. A task that is completed, archived, deleted or loses its date leaves the phone.
   - **House tasks stay off this list.** They are the tasks in the Donetick project named by
     `HOUSE_PROJECT` ("House Tasks"). If the project list cannot be read, the reminder sync stops
     for that run instead of guessing; task events still go out.
   - **Repeats are not converted yet.** A repeating capture becomes a one-off task with the
     phone's rule written into its notes, until check 5 shows what the phone really sends.
   - **Writes to Donetick** are four calls: create, complete, set due date, and rename or change
     notes. The last uses `/eapi/v1` (see §3). The service never deletes or archives a task.
   - **A reminder the service writes is rebuilt whole.** Extra alerts or a priority added on the
     phone are not kept the next time Donetick's side changes.
   - **A timed task** gets a reminder with a due time and one alert at that time, as agreed; an
     untimed task gets a date-only reminder with no alert.

   Checked before deploy: 112 built-in checks pass (the 54 from step 3 and 58 on reading and
   writing reminders and on every sync rule). Then the service ran against a real Donetick
   v0.1.91 and a CalDAV server (Radicale), both local:

   | Case | Result |
   | --- | --- |
   | Undated, timed and just-typed captures, shaped like the phone's | Pass. Tasks made with the right date and time; the just-typed one waited two minutes |
   | Tick a one-off, tick a repeating task, replay a stale tick | Pass. One completion each in Donetick's history |
   | Rename, re-date and add notes on the phone side | Pass. Notes with commas, `<`, `&` and line breaks survive the round trip |
   | Rename in Donetick, clear a date in Donetick | Pass. Reminder rewritten; reminder and event removed |
   | Delete a reminder | Pass. Written back on the next run |
   | Repeating capture, already-ticked capture, backlog task | Pass. One-off with the rule noted; left alone; no reminder |
   | Task in the House Tasks project; project list refused | Pass. No reminder; sync stopped for the run and nothing was written |
   | Runs with nothing to do, and a restart | Pass. Nothing written |

   Not provable off the real system, so to check after deploy:

   - Nextcloud's own change time for a reminder. Radicale gives none, so the local runs used the
     time inside the reminder; the real runs will use the server's.
   - Whether the phone keeps the fingerprint when it edits a reminder, and what it does when a
     reminder it made is swapped for another (expected: one disappears, one appears).
   - Nextcloud's trash bin: deleting a reminder moves it to the trash for 30 days. Its source
     (v35.0.4) clears a trashed item when one with the same UID is written again, which is what
     writing a reminder back does.
   - Checks 2, 5 and 6 on the phone.

   Deployed 2026-12-28, 8:51 PM Eastern (the pod restarted twice: once for the new script, once
   for the new setting):

   | Check | Result |
   | --- | --- |
   | The service starts with the capture list on | Pass. 112 checks passed at start |
   | Nextcloud's own change times | Pass. The log says change times come from the server |
   | The House Tasks project is found | Pass. Project 34, by name |
   | Captures on the real list | Pass. The four reminders David had added became tasks 34 to 37: the timed one kept 8:00 PM, the three undated ones were dated 2026-12-28. Each was swapped for its `task-<id>.ics` (Nextcloud answered 201 to each write and 204 to each delete) |
   | Runs after the first | Pass. Three more runs read the list and wrote nothing |
   | The phone shows the swap | Not seen yet. The phone had not fetched the list in the three minutes after the deploy |
   | Checks 2, 5 and 6 | Not run |

   Three chores ("Clean the bathroom", "Clean the toilet", "vacuum the bedroom floor") were in
   the "Chores" project by then, not "House Tasks". David moved them on purpose: they are his
   own. Being dated and not house tasks, they got reminders on his own list, as intended.
5. Move the House Tasks items into Donetick, then start the House Tasks mirror. The Donetick side
   is the "House Tasks" project: every task in it, dated or not, belongs on the Nextcloud House
   Tasks list and nowhere else.

   Written 2026-12-28, the same day as step 4 and at David's request before step 4 was deployed.
   It is off unless `HOUSE_LIST_URI` is set, and the HelmRelease sets it to
   `house-tasks_shared_by_shared`: the `shared` user's list under the name david's account sees
   it by.

   - **Nothing to move.** At 11:53 AM on 2026-12-28 all 21 items in the list were ticked from a
     phone, and the seven chores already existed in Donetick (four of them in the "House Tasks"
     project at the time of writing, three in "Chores"; see step 4's deploy notes). The
     ticked items stay in the list as its history; the service never touches a ticked reminder
     it did not write.
   - **Same rules as the capture list**, run a second time over a different set of tasks. Three
     things differ:

     | | Capture list | House list |
     | --- | --- | --- |
     | Shows | Active tasks that are not house tasks | Every open house task, backlog included |
     | A reminder added with no date | Becomes the owner's task, due that day | Becomes a house task and stays undated |
     | Alerts | A timed task alerts at its time | Never |

   - **Alerts on the shared list are a switch**, `HOUSE_LIST_ALERTS`. As first deployed the list
     was silent, because other people's phones read it, and a timed house task alerted the owner
     from its task event instead. Asked on 2026-12-28, David chose alerts on the list: a timed
     house task now alerts from its reminder on every phone that has the list, and its event is
     silent like every other timed task's. Flipping the switch rewrites the reminders already
     there; either way a timed task alerts once.
   - **A ticked house task leaves the list** on the next run unless it repeats, in which case it
     comes back with its next date. The list does not build up a history of ticked items from
     here on; Donetick has the history.
   - **A reminder anyone adds to the list becomes a house task**, assigned to the token's owner
     like every other task: Donetick has one user.
   - **A task moved into or out of the project** changes lists on the next run.
   - **If Donetick has no project of that name** the house list is left completely alone, and
     the log says so. Without the project nothing says which tasks are house tasks.
   - **Calendar events on the shared calendar** are not read or touched; "House Tasks" holds
     both kinds.
   - **Tududi still holds a two-way link to this list** in its database. Tududi is not deployed
     (`./tududi/ks.yaml` is commented out). If it is ever brought back, that link must be removed
     first, or two programs will be writing the same list.

   Checked before deploy: 129 built-in checks pass (17 new, on the house list rules, undated
   reminders and the event alert). Against the same local Donetick and CalDAV server as step 4,
   with a shared list built like the real one (a ticked item, a calendar event, two reminders
   added from a phone):

   | Case | Result |
   | --- | --- |
   | Dated, timed and backlog tasks in the project | Pass. Each got a reminder; none carries an alert; the timed one's event does |
   | Reminders added to the list, with and without a date | Pass. Both became tasks in the project; the undated one stayed undated |
   | Tick a backlog task and a repeating task | Pass. One left the list; the other came back with its next date |
   | Give a backlog task a date, rename a task | Pass. Both reached Donetick |
   | The ticked item and the calendar event | Pass. Untouched |
   | The capture list alongside | Pass. Unchanged, and no task appears on both lists |
   | Runs with nothing to do | Pass. Nothing written |

   Deployed 2026-12-28, 11:09 PM Eastern, with the list still silent:

   | Check | Result |
   | --- | --- |
   | The service starts with both lists on | Pass. 129 checks passed at start |
   | The shared list is readable under that name | Pass. 21 reminders read, with the server's change times |
   | House tasks on the real list | Pass. The four tasks in the project ("Clean tami's car", "Clean the kitchen", "mop the kitchen", "vacuum the living room") each got a reminder with its due date and no alert |
   | The 21 ticked items | Pass. Still there, untouched |
   | The capture list alongside | Pass. Its seven reminders unchanged |
   | Runs after the first | Pass. Nothing written |
   | What the family's phones show | Not seen |

   The alert switch came after that deploy: 134 built-in checks (5 new), and a local run with
   the switch on and then off moved the one alert of a timed house task from its event to its
   reminder and back. It was deployed 2026-12-30 at 9:33 PM Eastern. On its first run the service
   rewrote the two timed house reminders ("Clean the kitchen" and "Write floaters on the symptoms
   list") with an alert at their own time and took the alert off the second one's event; the
   untimed ones were left alone. "Clean the kitchen" was two days overdue at that moment, so its
   alert is in the past; whether a phone shows a past alert when it fetches one is not known.

   Seen in use between the two deploys, from Nextcloud's log and the two databases:

   | What happened | Result |
   | --- | --- |
   | David ticked a reminder on his Mac (2026-12-29, 7:31 PM) | Complete in Donetick 20 seconds later; reminder and event removed on the next run |
   | A family phone (iOS 26.6.1) added a timed reminder to House Tasks (2026-12-30, 6:04 PM) | A task in the "House Tasks" project two and a half minutes later, with its time kept; the phone's entry swapped for the task's |
   | The same phone re-saved three reminders the service had written | It kept the fingerprint, and added a start date equal to the due date and a sort order. The service saw no edit and wrote nothing. This settles step 4's question about the fingerprint |
   | Phones fetching | David's devices read the task events 41 times in 30 hours, "My Tasks" 5 times and House Tasks 9 times |
   | Donetick answered one 401 while it could not reach its database, then Nextcloud timed out while it restarted (2026-12-29, 7:06 to 7:08 PM) | The affected syncs were skipped; nothing was written or removed |
   | Home Assistant unreachable for six minutes (2026-12-30, 12:14 AM) | Fell back to Monday to Friday, as designed |
   | First run after the 7:00 AM wake | Timed out on 2026-12-28, 29 and 30; the next run worked each time |

   Still open: check 3 (did the phone buzz at 7:00 AM and stay silent at 7:30 and 8:00), check 2
   with the phone locked, and what a repeating capture looks like (check 5).
6. Remove the "DoneTick" subscription and the n8n workflow with its app password.

   **Not complete.** Two of the five objects were removed on 2026-12-31. The other three are still
   there, and the workflow among them is still active.

   The inventory, taken on 2026-12-30, found five:

   | Object | What was found |
   | --- | --- |
   | The "DoneTick" subscription in Nextcloud | David's only, with 11 cached events. His iPhone and Mac were also fetching the feed straight from Donetick. Whether that is how they follow the Nextcloud subscription or a subscription of their own is not known |
   | The Nextcloud app password "n8n" | Last used 2026-11-16, seconds before the n8n credential was made |
   | The n8n workflow "Donetick to Nextcloud Tasks Sync" | **Active, not dormant**, with a webhook that needs no login. It had never run in production: two manual runs on 2026-11-16, and Donetick has no webhook set to call it |
   | Its basic-auth credential in n8n | Used by this workflow only |
   | The Donetick calendar feed link | The one that fed the subscription. Nothing in `task-sync` uses it |

   Done 2026-12-31 at 3:44 PM Eastern, with David's sign-off under the team's "Live systems"
   decision, both in the Nextcloud pod's `cron` container:

   ```bash
   php /var/www/html/occ user:auth-tokens:delete david 236                  # the app password "n8n"
   php /var/www/html/occ dav:delete-subscription david <subscription uri>   # the "DoneTick" subscription
   ```

   | Check | Result |
   | --- | --- |
   | Both are gone | Pass. Neither the app password (row 236) nor the subscription (row 40) is left |
   | Nothing left behind by the subscription | Pass. No cached events, and its refresh job is gone |
   | `task-sync`'s own app password | Pass. Untouched |
   | `task-sync` keeps syncing | Pass. No 401 in Nextcloud's log, its reads were answered 207, and by 5:35 PM it had completed two ticked reminders and updated the capture list, the house list and the task events |

   Still David's to remove, and not done as of this writing:

   - The Donetick calendar feed link: Settings → Integrations → Calendar → Revoke.
   - The n8n workflow: Archive, then Delete. Until then it is still active and its webhook still
     open, though the Nextcloud password made for it no longer works.
   - The workflow's n8n credential: Delete, after the workflow.

   A day after the feed link is revoked, look in Traefik's log for 403s on the feed path
   (`chores/calendar`). One would mean a phone or Mac still has its own direct subscription,
   to be deleted on that device.
7. A runbook in `docs/kubernetes/`, and a heartbeat for the service.

## 7. What the research found

Read on 2026-12-27. "Unconfirmed" means no document or source code settles it.

**Donetick** (source at v0.1.92-beta.7, docs, releases):

- No CalDAV server, no Siri or Shortcuts support in the iOS app, and no issue or roadmap item for
  either. [donetick/donetick](https://github.com/donetick/donetick)
- A read-only calendar feed exists since v0.1.82: one event per dated task, next occurrence only.
  It cannot be completed from and cannot follow windows, which is why it is being removed here.
- API tokens on `/api/v1` with scopes since v0.1.90; a built-in MCP server since v0.1.89 (off by
  default). The published API page describes only the older external API.
  [API docs](https://docs.donetick.com/advance-settings/api),
  [webhook docs](https://docs.donetick.com/advance-settings/webhooks)
- [DonetickCalDAVBridge](https://github.com/PauwConsultancy/DonetickCalDAVBridge) is the only
  existing sync project. See the ADR for why it is not used.
- The [Home Assistant integration](https://github.com/donetick/donetick-hass-integration) exposes
  tasks as to-do lists and can complete and create them. It is not needed for this design.

**Apple:**

- A CalDAV account's lists still appear in Reminders, and one can be the Default List; user
  reports from 2024 and 2026 confirm Siri captures into it.
  [Apple guide](https://support.apple.com/guide/iphone/iph8739025dd/ios),
  [write-up](https://ryanvanmassenhoven.com/posts/Nextcloud-with-IOS/)
- Apple states some Reminders features need iCloud and names subtasks and urgent reminders. Tags
  are reported missing. Location reminders on a CalDAV list: unconfirmed.
  [Apple](https://support.apple.com/en-us/102484)
- There is no supported way to read iCloud Reminders from a server, and no Shortcuts trigger fires
  when a reminder is created.
- Since iOS 18 the Calendar app shows scheduled reminders behind a single switch. Whether that
  includes non-iCloud accounts: unconfirmed.
  [Apple guide](https://support.apple.com/guide/iphone/use-reminders-iph14f1d32a5/ios)
- iOS honouring an alarm written by the server on a CalDAV event, and what happens when that event
  moves: unconfirmed, hence check 3.
- Sync complaints with Nextcloud:
  [forum thread](https://help.nextcloud.com/t/ios-macos-dav-sync-doesn-t-fetch-updates-for-reminders-calendar/162247).

**Nextcloud and Home Assistant:**

- Calendar-object webhook events are documented from Nextcloud 32.
  [webhook_listeners](https://docs.nextcloud.com/server/32/admin_manual/webhook_listeners/index.html)
- Home Assistant's CalDAV calendar can create events but not update or delete them, and there is
  no service to move an event on any calendar.
  [source](https://github.com/home-assistant/core/blob/dev/homeassistant/components/caldav/calendar.py)

**Scheduling tools:** nothing mature writes calendar events for tasks inside allowed windows with
roll-over. [fluid-calendar](https://github.com/dotnetfactory/fluid-calendar) is the closest and
calls itself not ready for production; its CalDAV write-back is undocumented.
