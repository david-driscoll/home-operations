# Morpheus — History

## Core Context

- **Role:** Lead / Architect
- **Joined:** 2026-12-30

## Learnings

<!-- Append new learnings below -->

- 2026-12-31, leaving-soon revision (took over from Seraph after Neo's rejection): the sign-out note now lives in `write()` and the "Still saving" line follows `state.pending` through `syncSaving()`, so no caller has to remember either. Uncommitted, awaiting Neo.
- Headless Chromium in the paseo pod: the Playwright `chrome-headless-shell` lacks system libraries. `apt-get download` plus `dpkg-deb -x` into a temp dir, `LD_LIBRARY_PATH` (append, node needs its existing value) and a `FONTCONFIG_FILE` with one font get it running without installing anything.

- 2026-12-31, retrospective on the leaving-soon rejection: Neo approved the revision. When briefing or reviewing asynchronous writes, list every write (undo and bulk/list actions included) against every way it can end; a high check count does not show a missing row.

- 2026-12-31, leaving-soon write queue (took over from Seraph after Neo's rejection): all four write routes share one `Write()` that counts a request as received before its first await; `Settle()` waits for those, then for the Lanes, for at most 90 s. `Apply` answers per title after a read-back. Uncommitted, awaiting Neo.
- Jellyfin's `CreatePlaylist` throws on an unknown id it meets before it has settled the media type, while adding to an existing playlist skips unknown ids. A batched create therefore needs a fallback.

- 2027-01-01, retrospective on leaving-soon #3827: making a UI optimistic removes the pacing that hid slow writes. Ask what one real request costs and how deep the backlog gets before calling overlap safe; fast fakes cannot show it, and mine were fast too.
