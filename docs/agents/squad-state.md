# Sharing Squad's state

Squad's mutable state (decisions, histories, memory) is moving to a `squad-state`
git branch, shared through the private repository `home-operations/squad-state`
on the forge. The branch must never reach GitHub, where this repository is
public.

**Nothing calls these scripts yet.** The state is still tracked on `main`; the
migration is a later pull request with its own runbook.

## The scripts

All are under `scripts/`, need git 2.41 or newer and node, and run on macOS's
bash 3.2.

| Script | Does | Exit codes |
| --- | --- | --- |
| `squad-state-setup [url]` | Adds the `squad-state-forge` remote, strips Squad's git hook sections, runs the first sync | 0 ready, 1 not |
| `squad-state-sync` | Makes the local branch and the forge's the same, keeping both sides' writes | 0 in sync or no connection to the forge, 1 needs you |
| `squad-state-sync --hook start` | The same for a SessionStart hook: 25 seconds at most, prints one line only when you have to act | always 0 |
| `squad-state-collect` | Read-only: uncommitted, ignored and inbox state in every worktree | 0 none, 1 some |
| `squad-state-export [--force]` | Rollback: writes the branch's keys back under `.squad/` | 0 written, 1 not |
| `squad-upgrade [args]` | `squad upgrade`, cleaned up afterwards | 0 or 1 |
| `squad-state-tracked-check` | CI: fails if state or a Squad workflow is tracked. Off until the migration | 0 or 1 |

What sync does and refuses:

- It only talks to the remote named `squad-state-forge` (or
  `SQUAD_STATE_REMOTE`), and only if every URL of it ends in
  `home-operations/squad-state.git` and none is GitHub.
- It never prompts: SSH runs in batch mode with a 5 second connect timeout.
- Only a failed connection (name lookup, refused, no route, timeout) counts as
  "unreachable" and exits 0. A forge that answers and then refuses or stalls,
  a missing repository and a broken SSH setup all exit 1.
- Before a push, `scripts/private-domain-guard` reads every key that differs
  from the forge's. Without the age key it warns and pushes; `--hook start` does
  not show that warning. Without a working `sops` and `jq` it does not push.
- It refreshes the branch's read-only copies of `team.md` and `routing.md` from
  `origin/main` as last fetched.

Do not run plain `squad sync` or `squad install-hooks`: the first does not
converge and can push the branch to `origin`.

## First-time setup

The forge repository and this machine's credential have to exist first. Both are
David's to create.

**The paseo pod**, once per clone (worktrees share it):

```bash
cd <the checkout>
scripts/squad-state-setup
```

**A Mac**:

1. `git version` must say 2.41 or newer (Apple's git from older Xcode releases
   is 2.39; `brew install git`). `mise install` provides node, `sops` and `jq`.
2. Connect to the forge once by hand so its host key is accepted and your SSH
   key works, for example `git ls-remote <url>`. The scripts will not prompt.
3. `scripts/squad-state-setup`. Without the age key the URL cannot be built:
   pass it, `scripts/squad-state-setup ssh://git@git.<root domain>/home-operations/squad-state.git`.

Do this before the first Squad session in a clone: a clone that has never synced
does not have the team's state.

## Upgrading Squad

Only ever `scripts/squad-upgrade`. `squad upgrade` on its own installs git hooks
that push state to `origin`, and adds workflows and skills. The script refuses a
dirty tree, strips the hooks, deletes the new files under `.github/workflows/`,
`.github/skills/` and `.squad/casting-*.json`, and leaves changed tracked files
for you to review. Renovate never automerges a Squad update.

## When sync exits 1

Nothing is lost: what this clone wrote stays on its local `squad-state` branch.
Run `scripts/squad-state-sync` by hand and read the last line.

| It says | Do |
| --- | --- |
| `no remote` | `scripts/squad-state-setup` |
| `refusing` | `git remote -v`: point `squad-state-forge` at the forge repository, remove any other push URL |
| `never synced` | Get on a network that reaches the forge, then sync. Start no Squad session before that |
| `refused this machine's login or host key` | Fix the SSH key or accept the host key by hand |
| `the forge could not be read` | `git ls-remote squad-state-forge` shows git's own error, and its URL. Check that the repository exists, that this machine's key may read it, and `~/.ssh/config` |
| `refused the push or took too long` | Run it with `SQUAD_STATE_DEBUG=1`, which prints the forge's reason, and the URL. Usually this key may not write, or a server hook or branch rule says no |
| `fetching from it failed or took too long`, `did not finish in time` | Run it again; if it repeats, `SQUAD_STATE_DEBUG=1` shows git's errors |
| `needs sops and jq` | `mise install sops jq`, run from the checkout, then sync |
| `matched in key: <key>` | Rewrite that key through the state tools with `<root domain>` or `<tailnet>` in place of the name, then sync |
| `conflict git cannot settle: <key>` | Compare `git show squad-state:<key>` with `git show refs/remotes/squad-state-forge/squad-state:<key>`, write the agreed content to the local key, sync. A key that is on neither side is a name git made up: one side has a file where the other has a folder (the name ends in `~<commit>`), or one side renamed a folder the other added to. Move your own key so the two sides agree |
| `memory/index.json cannot be read, or is not valid JSON` | Fix that key, sync |
| `gave up after 10 tries` | Run it again; `SQUAD_STATE_DEBUG=1` shows git's errors, which include the URL |

The guard reads the newest version of each changed key, not the commits in
between: after a hit and a fix, the old text is still in the branch's history
and reaches the forge.

## Tests

```bash
node --test scripts/squad-state.test.ts
```

A local bare repository stands in for the forge. CI runs them on Linux and on
macOS with `/bin/bash` (`.github/workflows/squad-state.yaml`).
