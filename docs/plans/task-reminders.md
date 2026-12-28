# Task reminders: Siri, Donetick and the calendar as one system

**Status:** design agreed 2026-12-27 ([ADR 0008](../adr/0008-tasks-in-donetick-phone-via-nextcloud-list.md)).
Nothing is built. Three of the design's assumptions are not documented anywhere and can only be
confirmed on the owner's iPhone. Of the phone checks in §5 only the first was run; David chose on
2026-12-27 to skip the rest, so build steps 3 and 4 (§6) each end by confirming the one they depend
on. Owner: David.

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
| Old pieces | The "DoneTick" calendar subscription and the dormant n8n workflow "Donetick to Nextcloud Tasks Sync" (with its Nextcloud app password) are removed once this works. |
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
  removal in the source, so it is not used.
- There is no "changed since" route for tokens (`/api/v1/sync/changes` needs a browser session),
  so the service polls the task list and compares `updatedAt` / `syncVersion`.
- Donetick's webhook (`task.created`, `task.completed`, `task.skipped`) is used only to trigger an
  early poll. It has no retries and no update or delete event, so polling stays authoritative.
- A date-only due date is stored as 23:59:59 local. The service treats that as untimed.
- No token exists yet: none in git, none in OpenBao, and the `api_tokens` table is empty.

**Nextcloud** (`kubernetes/apps/equestria/home/nextcloud/`, 35.0.4, Tasks 0.18.1).

- Capture list: david's existing "My Tasks" list (empty today).
- House Tasks: the `shared` user's list, read-write to the `family` group. 16 items today, 4 with
  a due date, 3 repeating.
- Task events: a new calendar on david's account. No name is chosen yet; it must not be confused
  with the "My Tasks" list on the phone.
- Changes are read with the CalDAV `sync-collection` report. Nextcloud's `webhook_listeners`
  calendar-object events can shorten the delay but arrive through a background job (about 5
  minutes on default cron), so they are a nudge, not the mechanism.

**The service** (new, single-file .NET, next to Donetick in `equestria/home`).

- The window rules in §2 are pure functions of (now, task, workday, day off) and get unit tests.
- It keeps a small table mapping Donetick task id, reminder UID and task event UID. The phone is
  not guaranteed to preserve custom fields on a reminder, so the mapping cannot live there.
- Sync rules:
  - A reminder with no mapping is a capture: create the task, stamp today's date if it has none,
    convert any repeat rule, then write the result back to the reminder.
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
     `profile:read`. The token has all of those and more, including `chores:delete`; the service
     never deletes a task, so that scope is unused rather than needed.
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

   Still to do before step 4: give one Donetick task a date, see its event in Nextcloud and on
   the phone, and run check 3 at the next window start.
4. Two-way sync with the capture list. Siri capture works from here. Before moving on, confirm
   check 2: a task dated in Donetick reaches the phone while it is locked. Read what the phone
   writes for a repeating and a dated capture (checks 5 and 6) before fixing those rules.
5. Move the House Tasks items into Donetick, then start the House Tasks mirror.
6. Remove the "DoneTick" subscription and the n8n workflow with its app password.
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
