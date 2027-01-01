# The Squad

Seven AI members work on this repository, plus helpers. `.squad/` says who they
are and what they may do: [`team.md`](../../.squad/team.md) and
[`routing.md`](../../.squad/routing.md). The team decisions and member histories
are not files to open: read them through the Squad state tools
(`squad_state_read decisions.md`, `squad_state_read agents/<name>/history.md`).

| Piece | Where |
| --- | --- |
| Issues | `home-operations/squad` on the forge, private |
| Accounts, avatars, tokens, labels | `stacks/system/forgejo-bots.ts` |
| Posting as a member | `scripts/fj-as <member> …`, in the paseo pod |
| Handing out work | Ralph, `kubernetes/apps/agents/squad-ralph` |
| Pull requests | GitHub |

## From issue to merge

1. File an issue and label it `squad`. Ralph opens a tab for Morpheus, who adds
   acceptance criteria and one `squad:<member>` label.
2. Read it. If it should be built, add `ready`. Only David's own account counts:
   Ralph reads the issue's history and removes the label if anyone else added it.
3. Ralph labels it `in-progress` and opens that member's tab in the `squad`
   workspace in Paseo. Two at a time, triage included.
4. A member with a question comments, assigns David, adds `waiting` and stops.
   A comment from David resumes the same tab at Ralph's next run.
5. After the merge the member checks the change is live and closes the issue.

Skip triage by adding `squad:<member>` and `ready` together.

## Ralph

A script, not a model, run every 15 minutes. It stores nothing: labels hold an
issue's state, and a tab is found by the `squad-issue` label it was opened with.

```bash
kubectl -n agents logs -l app.kubernetes.io/name=squad-ralph --tail=50
kubectl -n agents create job --from=cronjob/squad-ralph ralph-now
```

- **Turning it on:** the `squad` workspace has to exist in Paseo first, as a
  worktree of this repository whose folder Claude Code trusts. Then set
  `DRY_RUN` to `"false"` in `cronjob.yaml`.
- **Turning it off:** set it back. Open tabs carry on.
- **An issue holds a slot with nobody on it:** remove `in-progress`. If `ready`
  is still there, Ralph starts it again.
- **Triage went wrong:** archive its tab, and Ralph opens a new one.
- **Paseo gets a new version:** nothing to do by hand. Renovate raises the image
  and Ralph's `@getpaseo/client` in one pull request
  ([how](../renovate-automerge.md#paseo-and-ralphs-client)).
