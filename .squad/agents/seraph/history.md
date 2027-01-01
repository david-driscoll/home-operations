# Seraph — History

## Core Context

- **Role:** Self-Hosted Apps Engineer
- **Joined:** 2026-12-30

## Learnings

<!-- Append new learnings below -->

- 2026-12-31 leaving-soon: the card lookahead is client-only in `resources/App.cs` (`LOOKAHEAD`, `art()` shared by render and prefetch). Save/Ignore still await the Jellyfin write before the next card shows.
- 2026-12-31 testing a ConfigMap web app in a real browser from paseo without secrets: fake the upstream APIs in a node server, run App.cs against it, drive `~/.cache/ms-playwright` headless shell with playwright-core. The pod lacks its libs and fonts: `apt-get download` them (own `Dir::State`/`Dir::Cache`) into a scratch dir, set `LD_LIBRARY_PATH` and a `FONTCONFIG_FILE`.

- 2026-12-31 leaving-soon: Save/Ignore are optimistic (`write`, `bringBack`, `fail` in App.cs). Attach failure handlers after `next()` has moved `state.current`, except sign-out, which reloads before then. A fake-backend browser run caught a banner covering the filter buttons that reading the code did not.

- 2027-01-01 leaving-soon: my "overlap is safe" call for #3827 checked correctness, not time. A write cost about 5 s on a 3,300-entry playlist (read all, then add), so optimistic swiping built a backlog. Measure upstream latency from the pod log before making a client optimistic.
- 2027-01-01 testing: a crashed harness orphaned its app on the port and later runs silently tested the old process. Refuse to start if the port already answers.
- 2027-01-01 Jellyfin playlist contents: database `jellyfin` (not `jellyfin-pg`, which is stale), table `LinkedChildren` joined to `BaseItems.SeriesId`.
