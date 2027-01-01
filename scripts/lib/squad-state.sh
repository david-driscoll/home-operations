# shellcheck shell=bash
#
# squad-state.sh -- sourced, not run. Shared by the squad-state scripts and
# squad-upgrade (docs/agents/squad-state.md).
#
# Bash 3.2 rules, because stock macOS runs these: no mapfile, no associative
# arrays, no ${x,,}, an empty "${a[@]}" is an unbound variable under `set -u`,
# and there is no `timeout` command.

# The variables here are read by the scripts that source this.
# shellcheck disable=SC2034
{
SQUAD_STATE_REMOTE="${SQUAD_STATE_REMOTE:-squad-state-forge}" # always named, never inferred
SQUAD_STATE_BRANCH=refs/heads/squad-state
SQUAD_STATE_TRACK="refs/remotes/$SQUAD_STATE_REMOTE/squad-state"

# Mutable state that belongs on the branch and never on `main` (git pathspecs).
SQUAD_STATE_PATHS=(
  .squad/decisions.md
  .squad/decisions/inbox
  ':(glob).squad/agents/*/history.md'
  .squad/memory
  .squad/identity
  .squad/rai/audit-trail.md
  .squad/fact-checker/audit-trail.md
  .squad/governance
)
# The rest of what can be lost with a worktree: archives and run logs.
SQUAD_STATE_EXTRA_PATHS=(
  .squad/decisions-archive.md
  ':(glob).squad/agents/*/history-archive.md'
  .squad/log
  .squad/orchestration-log
  .squad/sessions
)
}

# git 2.41 is the first with --attr-source, which the merge depends on.
squad_require_tools() {
  local v major minor
  command -v git >/dev/null 2>&1 || { echo "git 2.41 or newer is needed, and no git is on PATH"; return 1; }
  v="$(git version | awk '{print $3}')"
  major="${v%%.*}"
  minor="${v#*.}"
  minor="${minor%%.*}"
  if ! [[ "$major" =~ ^[0-9]+$ && "$minor" =~ ^[0-9]+$ ]] || ((major < 2 || (major == 2 && minor < 41))); then
    echo "git 2.41 or newer is needed, and this is git $v"
    return 1
  fi
  # Run it: a node that is on PATH but cannot start would otherwise read as an
  # unreachable forge, because every network call goes through it.
  node -e 0 >/dev/null 2>&1 || { echo "node is needed, and none on PATH runs"; return 1; }
}

# with_timeout SECONDS COMMAND...  -- exit 124 when it ran out of time.
# The whole process tree is killed: git leaves its ssh child behind otherwise.
with_timeout() {
  node -e '
    const { spawn, execFileSync } = require("node:child_process");
    const [seconds, command, ...args] = process.argv.slice(1);
    const child = spawn(command, args, { stdio: "inherit" });
    const tree = () => {
      let rows = [];
      try { rows = execFileSync("ps", ["-A", "-o", "pid=,ppid="], { encoding: "utf8" }).trim().split("\n").map((line) => line.trim().split(/\s+/).map(Number)); } catch {}
      const pids = [child.pid];
      for (let i = 0; i < pids.length; i++) for (const [pid, parent] of rows) if (parent === pids[i]) pids.push(pid);
      return pids;
    };
    const kill = (pids, signal) => { for (const pid of pids) try { process.kill(pid, signal); } catch {} };
    let expired = false;
    const timer = setTimeout(() => {
      expired = true;
      const pids = tree();
      kill(pids, "SIGTERM"); // git removes its lock files on TERM
      setTimeout(() => { kill(pids, "SIGKILL"); process.exit(124); }, 500);
    }, Number(seconds) * 1000);
    for (const signal of ["SIGINT", "SIGTERM"]) process.on(signal, () => { kill(tree(), signal); process.exit(130); });
    child.on("error", () => process.exit(127));
    child.on("exit", (code) => { if (expired) return; clearTimeout(timer); process.exit(code ?? 1); });
  ' -- "$@"
}

# Never prompt: a session hook has nobody to answer.
squad_batch_env() {
  local ssh="${GIT_SSH_COMMAND:-}"
  [[ -n "$ssh" ]] || ssh="$(git config core.sshCommand || true)"
  [[ -n "$ssh" ]] || ssh="${GIT_SSH:-ssh}"
  export GIT_SSH_COMMAND="$ssh -o BatchMode=yes -o ConnectTimeout=5"
  export GIT_TERMINAL_PROMPT=0 GIT_ASKPASS='' SSH_ASKPASS='' SSH_ASKPASS_REQUIRE=never GCM_INTERACTIVE=never
}

# The only place state may go: .../home-operations/squad-state.git, never GitHub.
squad_url_ok() {
  local url
  url="$(printf '%s' "$1" | tr '[:upper:]' '[:lower:]')"
  [[ "$url" != *github.com* ]] || return 1
  [[ "$url" == */home-operations/squad-state.git || "$url" == *:home-operations/squad-state.git ]]
}

# Checks every fetch and push URL of the remote. Never prints one.
squad_check_remote() {
  local urls url
  urls="$(git remote get-url --all "$SQUAD_STATE_REMOTE" 2>/dev/null)" || { echo "no remote '$SQUAD_STATE_REMOTE'; run scripts/squad-state-setup"; return 1; }
  urls="$urls
$(git remote get-url --push --all "$SQUAD_STATE_REMOTE" 2>/dev/null)"
  while IFS= read -r url; do
    [[ -n "$url" ]] || continue
    squad_url_ok "$url" || { echo "refusing: remote '$SQUAD_STATE_REMOTE' is GitHub, or its path does not end in home-operations/squad-state.git"; return 1; }
  done <<<"$urls"
}

# Remove Squad's sections from this clone's hooks; delete a hook that held
# nothing else. Anything around a section (hk's line) stays byte for byte.
squad_strip_hooks() {
  local dir h f
  dir="$(git rev-parse --git-path hooks)"
  for h in pre-commit pre-push post-commit post-merge post-rewrite post-checkout; do
    f="$dir/$h"
    [[ -f "$f" ]] || continue
    grep -q '^# --- squad-sync-hook ---$' "$f" || continue
    perl -0pi -e 's/\n?^# --- squad-sync-hook ---\n.*?^fi\n?//gms' "$f"
    if ! grep -qvE '^(#!.*)?$' "$f"; then
      rm -- "$f"
      echo "removed the $h hook (it held only Squad's section)"
    else
      echo "stripped Squad's section from the $h hook"
    fi
  done
}
