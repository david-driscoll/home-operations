---
status: accepted
---

# Tasks live in Donetick; the phone captures into a Nextcloud list and the calendar shows separate task events

The owner wants one set of tasks: a reminder spoken to Siri should sit beside the tasks already in
Donetick, be completable from either place, and appear on the calendar only outside work hours.
We decided that Donetick holds every **task** (GLOSSARY.md) and that a small custom service keeps
three Nextcloud collections in step with it:

- **The capture list.** The owner's Nextcloud task list is the iPhone's Default List, so a bare
  "Hey Siri, remind me to…" is stored in Nextcloud directly. The service turns each new entry into
  a Donetick task and mirrors active tasks back.
- **The House Tasks list.** The shared list family already use becomes a two-way mirror of the
  house tasks in Donetick.
- **A calendar of task events.** One event per active task, in its own calendar. Only these
  events roll; a task's due date is never rewritten to move it.

Donetick is the only place a task can be removed: a reminder deleted on the phone comes back.

## Considered options

- **Keep reminders in iCloud and read them through Home Assistant's iCloud integration.** Rejected.
  Apple has no supported server interface for iCloud Reminders, so this uses the private one with
  the Apple Account password and 2FA, can break without notice, and does not work with Advanced
  Data Protection. The cost of the choice we made is that tags, subtasks and (unconfirmed)
  location reminders do not work on a Nextcloud list, so location reminders stay in an iCloud
  list that this system never touches.
- **DonetickCalDAVBridge**, a community project that presents Donetick itself as a Reminders
  account. Rejected: two stars, memory-only state, self-described as AI-written, and limited by
  Donetick's older external API to name, notes and due date.
- **Move the reminder instead of a separate event**, relying on the iPhone Calendar's "Scheduled
  Reminders" switch. Rejected: rolling would overwrite the real due date every half hour, those
  writes would race the phone's own edits on a sync path with known reliability complaints, and
  whether Calendar shows reminders from a non-iCloud account is unconfirmed. The cost is that a
  task event cannot be ticked off; it carries a link to the task in Donetick instead.
- **n8n or Home Assistant as the engine.** Rejected. Home Assistant can create calendar events but
  cannot move or delete them, and n8n's CalDAV nodes do not handle tasks, so either would end up
  as large untestable code nodes around the same HTTP calls. The window rules are the part most
  worth unit-testing.
- **Nextcloud as the source of truth, Donetick as a mirror.** Rejected: Donetick owns the repeat
  schedules, and a deletion or sync fault on a phone should not be able to remove a task.

## Consequences

- The phone only fetches from Nextcloud (no push for third-party accounts), so a task event that
  rolls every half hour can look up to a fetch interval stale. Alerts are unaffected: an event is
  placed at the next window's start hours ahead, and the phone schedules the alert locally.
- Family have no Donetick login. Everything they do to a house task goes through the shared list
  and reaches Donetick as the owner.
- Several behaviours on the phone are assumed rather than documented. The plan
  ([`docs/plans/task-reminders.md`](../plans/task-reminders.md)) lists the phone checks that
  settle them and records which have been run.
