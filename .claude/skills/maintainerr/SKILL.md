---
name: maintainerr
description: "Maintainerr media cleanup in the homelab: rule groups, collections and why something was or was not deleted. Use when adding or changing a cleanup rule, when Maintainerr 'deletes' items that keep coming back, when files are never removed, or when working with the toolport-media `maintainerr` tools, the DVR recordings rule or the late-night shows rule."
---

# Maintainerr

Maintainerr runs in `equestria` (`kubernetes/apps/equestria/media/maintainerr`)
against **Jellyfin**, Sonarr, Radarr and Seerr. It is excluded from the nightly
shed, so it answers around the clock.

## How to reach it

| Path | Use it for |
| --- | --- |
| toolport-media, tools `maintainerr__maintainerr_*` | Everything routine: list/get/create/update rules, `test_rule` (dry run on one item), `execute_rules`, collection media, exclusions, postpone |
| `http://maintainerr.equestria.svc.cluster.local:6246/api` | What the tools leave out: logs, settings, collection logs. No auth in-cluster. Spec at `/api/swagger-json` |
| The web UI at `maintainerr.<root domain>` | Anything that changes WHAT a collection deletes |

Four tools ask for an MCP elicitation confirmation that toolport cannot relay,
so expect a refusal: `set_deletion_policy`, `delete_rule`, `add_to_collection`,
`remove_exclusion`. `/collections/handle` (run deletions now) and settings
writes are not exposed at all. Changing a deletion action is a human step, or a
deliberate raw-API call the user has asked for.

`GET /api/settings` masks its secrets. Do not go looking for them.

## The model

- A **rule group** owns one **collection** and is bound to one Jellyfin library
  and one data type (`movie`, `show`, `season`, `episode`).
- The **rule handler** (`0 0-23/8 * * *`) evaluates rules and adds or removes
  collection members. It never deletes anything.
- The **collection handler** (`0 0-23/12 * * *`) acts on members that have been
  in the collection for `deleteAfterDays`.
- `arrAction`: 0 delete, 1 unmonitor and delete all, 2 unmonitor and delete
  existing, 3 unmonitor, 4 do nothing, 5 delete show if empty, 6 unmonitor show
  if empty, 7 change quality profile.
- **Who deletes depends on the *arr selection.** With a Sonarr or Radarr server
  set on the collection, delete goes through that server and nowhere else. With
  none set, Maintainerr deletes through Jellyfin (`DELETE /Items/{id}`), which
  removes the file as the Jellyfin process.

A stored rule is JSON: `firstVal` is `[application, property]` (ids from
`GET /api/rules/constants`; 2 is Sonarr, 6 is Jellyfin), `action` is the
comparison (2 equals, 4 contains, 5 before, 6 after), `customVal` is
`{ruleTypeId, value}`, `operator` joins it to the previous rule (0 AND, 1 OR,
`null` for the first), and `section` groups rules. "Older than 30 days" is
`action: 5` with `customVal: {"ruleTypeId": 0, "value": "2592000"}` -- seconds,
not a date.

## Rule groups in this estate

| Group | Library | Rule | Action |
| --- | --- | --- | --- |
| Unwatched | Movies | (see the group) | Do nothing: a browsing collection |
| Delete old Late Night Shows | TV Shows | Sonarr tag `contemporary` AND Sonarr first air date before 30 days ago | Delete through Sonarr, 1 day after joining |
| Delete old DVR recordings | DVR | Jellyfin date added before 30 days ago | Delete through Jellyfin (no Sonarr server), 1 day after joining |

Tag a series `contemporary` in Sonarr to put it under the late-night rule.

**DVR recordings.** Dispatcharr records live broadcasts to
`/media/dvr/tv/{show}/S{season}E{episode}.mkv`. Sonarr never sees those files,
so only a no-Sonarr group can delete them, and such a group matches EVERYTHING
in its library -- which is why the recordings have their own Jellyfin library
(`DVR`) and must never be folded back into `TV Shows`. The rule goes by date
added (Jellyfin takes it from the file) because Dispatcharr's episode numbers
come from the EPG and are often wrong. Deleting through Jellyfin leaves the
recording's row behind in Dispatcharr's own DVR list.

## Reading a "deleted" count

- **"Removed season X episode Y" in the log does not mean a file went away.**
  It means the Sonarr call returned. If Sonarr has no file for that episode,
  nothing happened.
- **Phantom episodes.** Jellyfin's TheTVDB "Missing Episode Fetcher" (on for
  `TV Shows`, off for `DVR`) creates fileless placeholder episodes. Episode
  rules match them, the Sonarr delete is a no-op, and the next rule run adds
  them back -- thousands per run, which inflates `handledMediaAmount` and the
  collection log. In a collection's media they are the items with
  `mediaData.path: null`. Fixed upstream after 3.33.0
  (Maintainerr/Maintainerr#4196); harmless until then.
- **To see what really happened**, ask the owner of the file: Sonarr's
  `History` table (`EventType` 5 is a file deletion) through toolport-postgres,
  or the disk.

## Changing or adding a rule

1. Create it with `arrAction: 4` (do nothing) and run it
   (`POST /api/rules/{id}/execute`, or the `execute_rules` tool).
2. Read the collection's members (`GET /api/collections/media/{id}/content/1?size=N`)
   and check paths and dates are what you meant.
3. Only then set the real action, and say how many items and how much disk the
   first run will remove.

Maintainerr caches Jellyfin's library list for 30 minutes: a library created a
moment ago is missing from `GET /api/media-server/libraries` until then.

## Logs

- App log: `GET /api/logs/files`, then `/api/logs/files/<name>`. Timestamps are
  local (Eastern), `dd/mm/yyyy`.
- Per collection: `GET /api/collections/logs/{id}/content/1?size=N`; each entry
  carries the rule-by-rule evaluation that added or removed the item.
- Jellyfin 12 rejects `X-Emby-Token`; the header is
  `Authorization: MediaBrowser Token="<key>"`.
