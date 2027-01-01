# Neo — History

## Core Context

- **Role:** Code Reviewer
- **Joined:** 2026-12-30

## Learnings

<!-- Append new learnings below -->

- 2026-12-31 leaving-soon review: the page script can be tested without a browser by extracting the `<script>` body and running it in node `vm` with a stub DOM, fetch and Image; run HEAD's copy beside it to prove render() output is unchanged. Do not shorten the 6 s toast timer in the stub, or undo silently does nothing. This does not prove browser cache reuse.
- 2026-12-31 a Squad PR that carries any `.squad/` file, including a history line, is high-risk under the Merging decision and waits for David.

- 2026-12-31 leaving-soon optimistic writes: REJECTED. When a page reloads itself on 401, check every write verb for a report that survives the reload, not just the main one (the Undo DELETE was missed). When a screen shows "pending" text, check that every settle path redraws it, failures included. In a stub DOM, let the next card render before simulating a drag, or the test fails for its own reasons.

- 2026-12-31 leaving-soon revision: APPROVED after re-running the earlier checks plus new ones. An unauthenticated GET through the authentik outpost answers 302 straight to another origin, with no CORS header, so a page's `fetch` should see a network TypeError, not a 401 or `res.redirected`. Test a sign-out as a rejected fetch as well as a 401.

- 2027-01-01 leaving-soon: my approval of #3827 checked that overlapping writes were correct, not how long they would queue. When a client stops waiting for writes, measure the live write time against the user's pace.
- 2027-01-01 leaving-soon batched writes: REJECTED. For "reads wait for pending writes", check what a request awaits before it joins the queue. For batching, check that one bad item does not fail its neighbours. A node fake of Jellyfin and Maintainerr on localhost plus the built App, run for main and the branch, reproduces both in under two minutes.

- 2027-01-01 leaving-soon write queue revision: APPROVED. Running the built single-file app in the paseo pod needs `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` in every shell, or it exits at start for lack of ICU and looks like an app failure. Checks worth keeping for a wait-for-writes read: errors, cancels and 403/404 before the write joins its queue, a continuous write stream, another person's hung write, and the limit in real time.
