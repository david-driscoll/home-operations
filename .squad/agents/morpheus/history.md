# Morpheus — History

## Core Context

- **Role:** Lead / Architect
- **Joined:** 2026-12-30

## Learnings

<!-- Append new learnings below -->

- 2026-12-31, leaving-soon revision (took over from Seraph after Neo's rejection): the sign-out note now lives in `write()` and the "Still saving" line follows `state.pending` through `syncSaving()`, so no caller has to remember either. Uncommitted, awaiting Neo.
- Headless Chromium in the paseo pod: the Playwright `chrome-headless-shell` lacks system libraries. `apt-get download` plus `dpkg-deb -x` into a temp dir, `LD_LIBRARY_PATH` (append, node needs its existing value) and a `FONTCONFIG_FILE` with one font get it running without installing anything.

- 2026-12-31, retrospective on the leaving-soon rejection: Neo approved the revision. When briefing or reviewing asynchronous writes, list every write (undo and bulk/list actions included) against every way it can end; a high check count does not show a missing row.
