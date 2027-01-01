// The squad-state scripts against a local bare repository standing in for the
// forge. No network, no real Forgejo, no secrets.
//
//   node --test scripts/squad-state.test.ts
//
// SQUAD_TEST_BASH=/bin/bash runs the scripts with that bash (3.2 on macOS).
import assert from "node:assert/strict";
import { execFileSync, spawn, spawnSync } from "node:child_process";
import { chmodSync, cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, renameSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { after, describe, test } from "node:test";

const repoScripts = import.meta.dirname;
const FAKE_ROOT = "secret-zone.test";
const FAKE_TAILNET = "hidden-net.invalid";

const which = (name: string) => execFileSync("sh", ["-c", `command -v ${name}`], { encoding: "utf8" }).trim();
const realGit = which("git");

const sandboxes: string[] = [];
after(() => {
  for (const dir of sandboxes) rmSync(dir, { recursive: true, force: true });
});

function executable(path: string, body: string) {
  writeFileSync(path, body);
  chmodSync(path, 0o755);
}

// A copy of the scripts, so the guard finds no SOPS file and can never read a
// real secret; a PATH holding only the bash under test, git, node and the
// system tools; and a `timeout` that fails, because macOS has none.
function sandbox() {
  const root = realpathSync(mkdtempSync(join(tmpdir(), "squad-state-test-")));
  sandboxes.push(root);
  const tool = join(root, "tool", "scripts");
  mkdirSync(join(tool, "lib"), { recursive: true });
  for (const name of ["squad-state-sync", "squad-state-setup", "squad-state-collect", "squad-state-export", "squad-upgrade", "squad-state-tracked-check", "private-domain-guard", "private-name", "lib/squad-state.sh"]) {
    cpSync(join(repoScripts, name), join(tool, name));
  }
  const bin = join(root, "bin");
  mkdirSync(bin);
  mkdirSync(join(root, "home"));
  symlinkSync(which(process.env.SQUAD_TEST_BASH ?? "bash"), join(bin, "bash"));
  symlinkSync(realGit, join(bin, "git"));
  symlinkSync(process.execPath, join(bin, "node"));
  executable(join(bin, "timeout"), "#!/bin/sh\necho 'timeout is not on macOS' >&2\nexit 99\n");

  const env: Record<string, string> = {
    HOME: join(root, "home"),
    PATH: `${bin}:/usr/bin:/bin`,
    TMPDIR: root,
    GIT_CONFIG_NOSYSTEM: "1",
    GIT_AUTHOR_NAME: "t",
    GIT_AUTHOR_EMAIL: "t@example.invalid",
    GIT_COMMITTER_NAME: "t",
    GIT_COMMITTER_EMAIL: "t@example.invalid",
    PRIVATE_DOMAIN_ROOT: FAKE_ROOT,
    PRIVATE_DOMAIN_TAILNET: FAKE_TAILNET,
    // Some installs of node need it to start at all.
    ...(process.env.LD_LIBRARY_PATH ? { LD_LIBRARY_PATH: process.env.LD_LIBRARY_PATH } : {}),
  };

  const git = (cwd: string, ...args: string[]) =>
    execFileSync(realGit, ["-C", cwd, ...args], {
      encoding: "utf8",
      env,
      stdio: ["pipe", "pipe", "pipe"],
    }).trim();

  const run = (cwd: string, script: string, args: string[] = [], extra: Record<string, string> = {}) => {
    const started = Date.now();
    const r = spawnSync(join(bin, "bash"), [join(tool, script), ...args], {
      cwd,
      env: { ...env, ...extra },
      encoding: "utf8",
      timeout: 120_000,
    });
    return {
      code: r.status,
      out: r.stdout,
      err: r.stderr,
      all: r.stdout + r.stderr,
      ms: Date.now() - started,
    };
  };

  // The forge: a bare repository at the path the scripts insist on.
  const forge = join(root, "forge", "home-operations", "squad-state.git");
  mkdirSync(forge, { recursive: true });
  git(forge, "init", "-q", "--bare", "-b", "squad-state");

  // The public repository's stand-in, with the static files on main.
  const origin = join(root, "origin");
  mkdirSync(origin);
  git(origin, "init", "-q", "-b", "main");
  mkdirSync(join(origin, ".squad"));
  writeFileSync(join(origin, ".squad/team.md"), "# Team v1\n");
  writeFileSync(join(origin, ".squad/routing.md"), "# Routing v1\n");
  writeFileSync(join(origin, ".gitignore"), ".squad/log/\n.squad/decisions/inbox/\n");
  git(origin, "add", "-A");
  git(origin, "commit", "-qm", "main");

  // Commit keys onto a clone's squad-state branch the way Squad does: plumbing,
  // never the working tree. null deletes.
  const put = (repo: string, files: Record<string, string | null>) => {
    const index = join(root, `index-${Math.random().toString(36).slice(2)}`);
    const plumb = (args: string[], input?: string) =>
      execFileSync(realGit, ["-C", repo, ...args], {
        encoding: "utf8",
        env: { ...env, GIT_INDEX_FILE: index },
        input,
        stdio: ["pipe", "pipe", "pipe"],
      }).trim();
    let parent = "";
    try {
      parent = plumb(["rev-parse", "-q", "--verify", "refs/heads/squad-state"]);
      plumb(["read-tree", parent]);
    } catch {}
    for (const [key, content] of Object.entries(files)) {
      if (content === null) plumb(["update-index", "--force-remove", key]);
      else {
        const blob = plumb(["hash-object", "-w", "--stdin"], content);
        plumb(["update-index", "--add", "--cacheinfo", `100644,${blob},${key}`]);
      }
    }
    const tree = plumb(["write-tree"]);
    const commit = plumb(["commit-tree", tree, ...(parent ? ["-p", parent] : []), "-m", "state"]);
    plumb(["update-ref", "refs/heads/squad-state", commit]);
    rmSync(index, { force: true });
  };

  const read = (repo: string, key: string) =>
    execFileSync(realGit, ["-C", repo, "show", `squad-state:${key}`], {
      encoding: "utf8",
      env,
      stdio: ["pipe", "pipe", "pipe"],
    });
  const append = (repo: string, key: string, text: string) => put(repo, { [key]: read(repo, key) + text });

  // What the migration puts on the forge.
  const SEED: Record<string, string> = {
    ".gitattributes": "*.md merge=union\n*.jsonl merge=union\nlog/** merge=union\norchestration-log/** merge=union\nteam.md -merge\nrouting.md -merge\n*.json -merge\n",
    "decisions.md": "# Decisions\n",
    "agents/tank/history.md": "# Tank\n",
    "agents/seraph/history.md": "# Seraph\n",
    "memory/index.json": "[]\n",
    "team.md": "# Team v1\n",
    "routing.md": "# Routing v1\n",
  };
  const seed = () => {
    const s = join(root, "seed");
    git(root, "init", "-q", "seed");
    put(s, SEED);
    git(s, "push", "-q", forge, "squad-state");
  };

  const clone = (name: string, { remote = true, synced = true } = {}) => {
    const dir = join(root, name);
    git(root, "clone", "-q", origin, dir);
    if (remote) git(dir, "remote", "add", "squad-state-forge", forge);
    if (synced) {
      const r = run(dir, "squad-state-sync");
      assert.equal(r.code, 0, r.all);
    }
    return dir;
  };

  const sync = (dir: string, extra: Record<string, string> = {}) => run(dir, "squad-state-sync", [], extra);
  const hook = (dir: string, extra: Record<string, string> = {}) => run(dir, "squad-state-sync", ["--hook", "start"], extra);
  const ok = (dir: string) => {
    const r = sync(dir);
    assert.equal(r.code, 0, r.all);
    return r;
  };
  const head = (repo: string) => git(repo, "rev-parse", "squad-state");
  const converged = (...repos: string[]) => {
    for (const repo of repos) assert.equal(head(repo), head(forge));
  };

  return {
    root,
    tool,
    bin,
    env,
    forge,
    origin,
    git,
    run,
    put,
    read,
    append,
    seed,
    clone,
    sync,
    hook,
    ok,
    head,
    converged,
  };
}

// A forge already seeded and two clones that have each synced once.
function pair() {
  const s = sandbox();
  s.seed();
  return { ...s, a: s.clone("A"), b: s.clone("B") };
}

const entry = (who: string) => `\n### 2027-01-01: ${who}\n\n**By:** x\n\n**What:** w\n\n**Applies to:** all\n\nRule ${who}.\n`;

describe("sync", () => {
  test("one side wrote", () => {
    const s = pair();
    s.append(s.a, "agents/tank/history.md", "\nfrom A\n");
    s.ok(s.a);
    s.ok(s.b);
    assert.equal(s.read(s.b, "agents/tank/history.md"), "# Tank\n\nfrom A\n");
    s.converged(s.a, s.b);
    assert.equal(s.git(s.a, "status", "--porcelain"), "");
  });

  test("both wrote different keys", () => {
    const s = pair();
    s.append(s.a, "agents/tank/history.md", "from A\n");
    s.append(s.b, "agents/seraph/history.md", "from B\n");
    s.ok(s.a);
    s.ok(s.b);
    s.ok(s.a);
    s.converged(s.a, s.b);
    assert.match(s.read(s.a, "agents/seraph/history.md"), /from B/);
    assert.match(s.read(s.b, "agents/tank/history.md"), /from A/);
  });

  test("both appended to decisions.md and to one history.md: whole entries", () => {
    const s = pair();
    for (const [repo, who] of [
      [s.a, "A"],
      [s.b, "B"],
    ]) {
      s.append(repo, "decisions.md", entry(who));
      s.append(repo, "agents/tank/history.md", `\n- from ${who}`);
    }
    s.ok(s.a);
    s.ok(s.b);
    s.ok(s.a);
    s.converged(s.a, s.b);
    const decisions = s.read(s.a, "decisions.md");
    assert.ok(decisions.includes(entry("A")), decisions);
    assert.ok(decisions.includes(entry("B")), decisions);
    const history = s.read(s.a, "agents/tank/history.md");
    assert.match(history, /^- from A$/m);
    assert.match(history, /^- from B$/m);
  });

  test("both created the same new key", () => {
    const s = pair();
    s.put(s.a, { "sessions/retro.md": "# Retro\nfrom A\n" });
    s.put(s.b, { "sessions/retro.md": "# Retro\nfrom B\n" });
    s.ok(s.a);
    s.ok(s.b);
    s.ok(s.a);
    s.converged(s.a, s.b);
    assert.match(s.read(s.a, "sessions/retro.md"), /from A[\s\S]*from B/);
  });

  test("memory/index.json merges by id", () => {
    const s = pair();
    const list = (...ids: string[]) =>
      `${JSON.stringify(
        ids.map(id => ({ id })),
        null,
        2,
      )}\n`;
    s.put(s.a, { "memory/index.json": list("a") });
    s.put(s.b, { "memory/index.json": list("b") });
    s.ok(s.a);
    s.ok(s.b);
    s.ok(s.a);
    s.converged(s.a, s.b);
    const ids = JSON.parse(s.read(s.a, "memory/index.json")).map((e: { id: string }) => e.id);
    assert.deepEqual(ids.sort(), ["a", "b"]);
  });

  test("an unreadable index.json stops the merge instead of emptying it", () => {
    const s = pair();
    s.put(s.a, { "memory/index.json": '[{"id":"a"}]\n' });
    s.put(s.b, { "memory/index.json": "not json\n" });
    s.ok(s.a);
    const before = s.head(s.forge);
    const r = s.sync(s.b);
    assert.equal(r.code, 1, r.all);
    assert.equal(s.head(s.forge), before);
  });

  test("unrelated histories: the clone wrote before its first fetch", () => {
    const s = sandbox();
    s.seed();
    const c = s.clone("C", { synced: false });
    s.put(c, {
      "agents/tank/history.md": "- from fresh C\n",
      "decisions.md": "### C early decision\n",
    });
    s.ok(c);
    s.converged(c);
    assert.match(s.read(c, "agents/tank/history.md"), /# Tank/);
    assert.match(s.read(c, "agents/tank/history.md"), /from fresh C/);
    assert.match(s.read(c, "decisions.md"), /# Decisions/);
    assert.match(s.read(c, "decisions.md"), /C early decision/);
    assert.equal(s.read(c, "agents/seraph/history.md"), "# Seraph\n");
  });

  test("forge unreachable, then back", () => {
    const s = pair();
    renameSync(s.forge, `${s.forge}.down`);
    s.append(s.a, "agents/tank/history.md", "offline A\n");
    s.append(s.b, "agents/tank/history.md", "offline B\n");
    for (const repo of [s.a, s.b]) {
      const r = s.sync(repo);
      assert.equal(r.code, 0, r.all);
      assert.match(r.err, /kept locally/);
    }
    renameSync(`${s.forge}.down`, s.forge);
    s.ok(s.a);
    s.ok(s.b);
    s.ok(s.a);
    s.converged(s.a, s.b);
    assert.match(s.read(s.a, "agents/tank/history.md"), /offline A/);
    assert.match(s.read(s.a, "agents/tank/history.md"), /offline B/);
  });

  test("unreachable and never synced needs a person, with or without local writes", () => {
    const s = sandbox();
    const c = s.clone("C", { synced: false });
    rmSync(s.forge, { recursive: true });
    assert.equal(s.sync(c).code, 1);
    s.put(c, { "decisions.md": "early\n" });
    assert.equal(s.sync(c).code, 1);
  });

  test("a refused login needs a person", () => {
    const s = sandbox();
    s.seed();
    const a = s.clone("A");
    executable(join(s.bin, "deny-ssh"), "#!/bin/sh\necho 'git@host: Permission denied (publickey).' >&2\nexit 255\n");
    s.git(a, "remote", "set-url", "squad-state-forge", "ssh://git@example.invalid/home-operations/squad-state.git");
    const r = s.sync(a, { GIT_SSH_COMMAND: join(s.bin, "deny-ssh") });
    assert.equal(r.code, 1, r.all);
    assert.doesNotMatch(r.all, /example\.invalid/);
  });

  test("a hung connection is cut off, in batch mode, and leaves nothing running", () => {
    const s = pair();
    const seen = join(s.root, "ssh-args");
    const pidFile = join(s.root, "sleep-pid");
    executable(join(s.bin, "hang-ssh"), `#!/bin/sh\necho "$@" >>"${seen}"\nsleep 60 &\necho $! >>"${pidFile}"\nwait\n`);
    s.git(s.a, "remote", "set-url", "squad-state-forge", "ssh://git@example.invalid/home-operations/squad-state.git");
    const hang = {
      GIT_SSH_COMMAND: join(s.bin, "hang-ssh"),
      SQUAD_STATE_TIMEOUT: "2",
    };
    const r = s.sync(s.a, hang);
    assert.equal(r.code, 0, r.all);
    assert.match(r.err, /unreachable/);
    assert.ok(r.ms < 15_000, `took ${r.ms} ms`);
    assert.match(readFileSync(seen, "utf8"), /-o BatchMode=yes -o ConnectTimeout=5/);

    // The hook's overall limit, with the per-operation one out of the way.
    const h = s.hook(s.a, {
      ...hang,
      SQUAD_STATE_TIMEOUT: "60",
      SQUAD_STATE_HOOK_LIMIT: "2",
    });
    assert.equal(h.code, 0, h.all);
    assert.equal(h.all, "");
    assert.ok(h.ms < 15_000, `took ${h.ms} ms`);
    for (const pid of readFileSync(pidFile, "utf8").trim().split("\n")) {
      assert.throws(() => process.kill(Number(pid), 0), `sleep ${pid} survived`);
    }
  });

  test("concurrent writers lose nothing", async () => {
    const s = pair();
    const done: string[] = [];
    const syncAsync = (cwd: string) =>
      new Promise<void>(resolve => {
        spawn(join(s.bin, "bash"), [join(s.tool, "squad-state-sync")], {
          cwd,
          env: s.env,
          stdio: "ignore",
        }).on("close", () => resolve());
      });
    // Two writers per clone, each appending to its own key and syncing at once.
    const writer = async (repo: string, who: string) => {
      for (let i = 1; i <= 4; i++) {
        s.put(repo, { [`log/${who}-${i}.md`]: `${who}-${i}\n` });
        done.push(`log/${who}-${i}.md`);
        await syncAsync(repo);
      }
    };
    await Promise.all([writer(s.a, "a1"), writer(s.a, "a2"), writer(s.b, "b1"), writer(s.b, "b2")]);
    s.ok(s.a);
    s.ok(s.b);
    s.ok(s.a);
    s.converged(s.a, s.b);
    const keys = s.git(s.forge, "ls-tree", "-r", "--name-only", "squad-state");
    for (const key of done) assert.ok(keys.includes(key), `lost ${key}`);
  });

  test("static copies only move forwards", () => {
    const s = pair();
    writeFileSync(join(s.origin, ".squad/routing.md"), "# Routing v2\n");
    s.git(s.origin, "commit", "-qam", "routing v2");
    s.git(s.a, "fetch", "-q", "origin");
    s.ok(s.a);
    s.ok(s.b); // B has not fetched main, and must not put v1 back
    s.ok(s.a);
    assert.equal(s.read(s.forge, "routing.md"), "# Routing v2\n");
    s.converged(s.a, s.b);
  });

  test("git older than 2.41 is said plainly", () => {
    const s = pair();
    rmSync(join(s.bin, "git"));
    executable(join(s.bin, "git"), `#!/bin/sh\n[ "$1" = version ] && { echo 'git version 2.39.5 (Apple Git-154)'; exit 0; }\nexec "${realGit}" "$@"\n`);
    const r = s.sync(s.a);
    assert.equal(r.code, 1);
    assert.match(r.err, /git 2\.41 or newer is needed.*2\.39\.5/);
  });
});

describe("guard", () => {
  test("a hit blocks the push, names the key, never prints the text", () => {
    const s = pair();
    const before = s.head(s.forge);
    s.append(s.a, "agents/tank/history.md", `see wiki.${FAKE_ROOT}\n`);
    s.append(s.a, "agents/seraph/history.md", "harmless\n");
    const r = s.sync(s.a);
    assert.equal(r.code, 1, r.all);
    assert.match(r.err, /key: agents\/tank\/history\.md/);
    assert.doesNotMatch(r.all, /secret-zone/);
    assert.doesNotMatch(r.all, /agents\/seraph/);
    assert.equal(s.head(s.forge), before);
    assert.match(s.read(s.a, "agents/tank/history.md"), /secret-zone/);

    s.put(s.a, { "agents/tank/history.md": "# Tank\nfixed\n" });
    s.ok(s.a);
    s.converged(s.a);
  });

  test("a hit in a merge keeps both sides locally and pushes neither", () => {
    const s = pair();
    s.append(s.b, "agents/seraph/history.md", "from B\n");
    s.ok(s.b);
    const before = s.head(s.forge);
    s.append(s.a, "decisions.md", `host.${FAKE_TAILNET}\n`);
    const r = s.sync(s.a);
    assert.equal(r.code, 1, r.all);
    assert.equal(s.head(s.forge), before);
    assert.match(s.read(s.a, "agents/seraph/history.md"), /from B/);
    assert.match(s.read(s.a, "decisions.md"), /hidden-net/);
  });

  test("without an age key it warns and pushes", () => {
    const s = pair();
    s.append(s.a, "decisions.md", "anything\n");
    const r = s.sync(s.a, {
      PRIVATE_DOMAIN_ROOT: "",
      PRIVATE_DOMAIN_TAILNET: "",
    });
    assert.equal(r.code, 0, r.all);
    assert.match(r.err, /WARNING.*guard could not run/);
    s.converged(s.a);
  });

  test("a guard that cannot be run at all blocks the push", () => {
    const s = pair();
    const before = s.head(s.forge);
    rmSync(join(s.tool, "private-domain-guard"));
    s.append(s.a, "decisions.md", "anything\n");
    const r = s.sync(s.a);
    assert.equal(r.code, 1, r.all);
    assert.match(r.err, /could not be run/);
    assert.equal(s.head(s.forge), before);
  });
});

describe("remote", () => {
  for (const [what, url] of [
    ["GitHub over SSH", "git@github.com:home-operations/squad-state.git"],
    ["GitHub over HTTPS", "https://GitHub.com/home-operations/squad-state.git"],
    ["a wrong path", "ssh://git@example.invalid/home-operations/other.git"],
    ["a longer owner", "git@example.invalid:not-home-operations/squad-state.git"],
  ]) {
    test(`${what} is refused`, () => {
      const s = pair();
      s.git(s.a, "remote", "set-url", "squad-state-forge", url);
      s.append(s.a, "decisions.md", "x\n");
      const r = s.sync(s.a);
      assert.equal(r.code, 1, r.all);
      assert.match(r.err, /refusing/);
      assert.doesNotMatch(r.all, /example\.invalid/);
    });
  }

  test("a second push URL pointing at GitHub is refused", () => {
    const s = pair();
    s.git(s.a, "remote", "set-url", "--add", "--push", "squad-state-forge", s.forge);
    s.git(s.a, "remote", "set-url", "--add", "--push", "squad-state-forge", "git@github.com:x/y.git");
    assert.equal(s.sync(s.a).code, 1);
  });
});

describe("--hook start", () => {
  const oneLine = (r: { code: number | null; out: string; all: string }) => {
    assert.equal(r.code, 0, r.all);
    assert.equal(r.out.trim().split("\n").length, 1, r.all);
    return r.out;
  };

  test("says nothing when all is well", () => {
    const s = pair();
    s.append(s.a, "decisions.md", "x\n");
    const r = s.hook(s.a);
    assert.equal(r.code, 0, r.all);
    assert.equal(r.all, "");
    s.converged(s.a);
  });

  test("never set up", () => {
    const s = sandbox();
    const c = s.clone("C", { remote: false, synced: false });
    assert.match(oneLine(s.hook(c)), /never set up/);
  });

  test("a refused remote, a guard hit, not a checkout, a bad argument", () => {
    const s = pair();
    s.append(s.a, "decisions.md", `${FAKE_ROOT}\n`);
    assert.match(oneLine(s.hook(s.a)), /a person is needed: not pushed/);
    s.git(s.b, "remote", "set-url", "squad-state-forge", "https://github.com/x");
    assert.match(oneLine(s.hook(s.b)), /a person is needed: refusing/);
    oneLine(s.hook(s.root, { GIT_CEILING_DIRECTORIES: s.root }));
    assert.equal(s.run(s.a, "squad-state-sync", ["--hook", "stop"]).code, 0);
  });

  test("state files on disk that are not on the branch", () => {
    const s = pair();
    mkdirSync(join(s.a, ".squad/agents/tank"), { recursive: true });
    mkdirSync(join(s.a, ".squad/decisions/inbox"), { recursive: true });
    // Identical to the branch: already safe, not counted.
    writeFileSync(join(s.a, ".squad/agents/tank/history.md"), "# Tank\n");
    assert.equal(s.hook(s.a).out, "");
    writeFileSync(join(s.a, ".squad/decisions.md"), "only on disk\n");
    writeFileSync(join(s.a, ".squad/decisions/inbox/x.md"), "ignored\n");
    assert.match(oneLine(s.hook(s.a)), /2 state file\(s\)/);
  });
});

// The hk line in this clone's real hooks, and Squad 2.0.0's chained section.
const HK = `#!/bin/sh\ntest "\${HK:-1}" = "0" || { exec mise x -- hk run pre-push --from-hook "$@"; }\n`;
const SECTION = `# --- squad-sync-hook ---\n# Installed by: squad init\nif [ -z "$SQUAD_SYNC_ACTIVE" ]; then\n  for b in x; do\n    if true; then\n      true\n    fi\n  done\nfi\n`;

describe("setup", () => {
  test("adds the remote, strips Squad's hooks, syncs", () => {
    const s = sandbox();
    s.seed();
    const c = s.clone("C", { remote: false, synced: false });
    const hooks = join(c, ".git/hooks");
    executable(join(hooks, "pre-push"), `${HK}\n${SECTION}`);
    executable(join(hooks, "post-merge"), `#!/bin/sh\n${SECTION}`);
    executable(join(hooks, "pre-commit"), HK);
    const r = s.run(c, "squad-state-setup", [s.forge]);
    assert.equal(r.code, 0, r.all);
    assert.equal(readFileSync(join(hooks, "pre-push"), "utf8"), HK);
    assert.equal(readFileSync(join(hooks, "pre-commit"), "utf8"), HK);
    assert.ok(!existsSync(join(hooks, "post-merge")));
    assert.ok(!r.all.includes(s.forge), r.all);
    s.converged(c);
    assert.equal(s.run(c, "squad-state-setup").code, 0, "safe to run again");
  });

  test("builds the URL from the root domain and never prints it", () => {
    const s = sandbox();
    const c = s.clone("C", { remote: false, synced: false });
    const seen = join(s.root, "ssh-args");
    executable(join(s.bin, "fail-ssh"), `#!/bin/sh\necho "$@" >>"${seen}"\nexit 255\n`);
    const r = s.run(c, "squad-state-setup", [], {
      ROOT_DOMAIN: "example.invalid",
      GIT_SSH_COMMAND: join(s.bin, "fail-ssh"),
    });
    assert.equal(r.code, 1, r.all);
    assert.doesNotMatch(r.all, /example\.invalid/);
    assert.equal(s.git(c, "remote", "get-url", "squad-state-forge"), "ssh://git@git.example.invalid/home-operations/squad-state.git");
  });

  test("no URL and no readable domain, or a GitHub URL: not ready, no remote", () => {
    const s = sandbox();
    const c = s.clone("C", { remote: false, synced: false });
    assert.equal(s.run(c, "squad-state-setup").code, 1);
    const url = "https://github.com/home-operations/squad-state.git";
    assert.equal(s.run(c, "squad-state-setup", [url]).code, 1);
    assert.equal(s.git(c, "remote"), "origin");
  });
});

describe("collect and export", () => {
  test("collect lists state in every worktree", () => {
    const s = pair();
    assert.equal(s.run(s.a, "squad-state-collect").code, 0);
    const wt = join(s.root, "A-wt");
    s.git(s.a, "worktree", "add", "-q", wt, "-b", "wt");
    mkdirSync(join(wt, ".squad/decisions/inbox"), { recursive: true });
    mkdirSync(join(wt, ".squad/log"), { recursive: true });
    writeFileSync(join(wt, ".squad/decisions.md"), "new\n");
    writeFileSync(join(wt, ".squad/decisions/inbox/x.md"), "x\n");
    writeFileSync(join(wt, ".squad/log/run.md"), "x\n");
    writeFileSync(join(s.a, ".squad/team.md"), "static, not state\n");
    const r = s.run(s.a, "squad-state-collect");
    assert.equal(r.code, 1, r.all);
    assert.deepEqual(r.out.trim().split("\n").sort(), [`${wt}\tignored\t.squad/decisions/inbox/x.md`, `${wt}\tignored\t.squad/log/run.md`, `${wt}\tuntracked\t.squad/decisions.md`]);
  });

  test("collect lists a committed inbox item", () => {
    const s = pair();
    mkdirSync(join(s.a, ".squad/decisions/inbox"), { recursive: true });
    writeFileSync(join(s.a, ".squad/decisions/inbox/y.md"), "y\n");
    s.git(s.a, "add", "-f", ".squad/decisions/inbox/y.md");
    s.git(s.a, "commit", "-qm", "inbox");
    const r = s.run(s.a, "squad-state-collect");
    assert.equal(r.code, 1, r.all);
    assert.match(r.out, /\tinbox\t\.squad\/decisions\/inbox\/y\.md/);
  });

  test("export writes the keys back, but not over unsaved work", () => {
    const s = pair();
    mkdirSync(join(s.a, ".squad"), { recursive: true });
    writeFileSync(join(s.a, ".squad/decisions.md"), "unsaved\n");
    assert.equal(s.run(s.a, "squad-state-export").code, 1);
    assert.equal(readFileSync(join(s.a, ".squad/decisions.md"), "utf8"), "unsaved\n");
    assert.ok(!existsSync(join(s.a, ".squad/agents")), "wrote nothing");
    const r = s.run(s.a, "squad-state-export", ["--force"]);
    assert.equal(r.code, 0, r.all);
    for (const key of ["decisions.md", "agents/tank/history.md"]) {
      assert.equal(readFileSync(join(s.a, ".squad", key), "utf8"), s.read(s.a, key));
    }
    assert.ok(!existsSync(join(s.a, ".squad/.gitattributes")));
    assert.equal(s.run(s.a, "squad-state-export").code, 0);
  });

  test("export without a branch exits 1", () => {
    const s = sandbox();
    const c = s.clone("C", { synced: false });
    assert.equal(s.run(c, "squad-state-export").code, 1);
  });
});

describe("upgrade and CI check", () => {
  const fakeSquad = (s: ReturnType<typeof sandbox>, exit = 0) => {
    const path = join(s.bin, `squad-${exit}`);
    executable(
      path,
      `#!/bin/sh
[ "$1" = upgrade ] || exit 9
mkdir -p .github/workflows .github/skills/new .squad
echo x > .github/workflows/squad-ci.yml
echo x > .github/skills/new/SKILL.md
echo x > .squad/casting-policy.json
echo changed >> .squad/team.md
printf '#!/bin/sh\\n# --- squad-sync-hook ---\\nif true; then\\n  true\\nfi\\n' > .git/hooks/post-commit
exit ${exit}
`,
    );
    return path;
  };

  for (const exit of [0, 3]) {
    test(`cleans up after an upgrade that exits ${exit}`, () => {
      const s = sandbox();
      const c = s.clone("C", { remote: false, synced: false });
      const r = s.run(c, "squad-upgrade", [], {
        SQUAD_CLI: fakeSquad(s, exit),
      });
      assert.equal(r.code, exit ? 1 : 0, r.all);
      assert.equal(s.git(c, "status", "--porcelain", "--untracked-files=all"), "M .squad/team.md");
      assert.ok(!existsSync(join(c, ".git/hooks/post-commit")));
    });
  }

  test("refuses a dirty tree", () => {
    const s = sandbox();
    const c = s.clone("C", { remote: false, synced: false });
    writeFileSync(join(c, "dirt"), "x\n");
    const r = s.run(c, "squad-upgrade", [], { SQUAD_CLI: fakeSquad(s) });
    assert.equal(r.code, 1);
    assert.match(r.err, /not clean/);
    assert.ok(!existsSync(join(c, ".github")));
  });

  test("the tracked check reports until enforced", () => {
    const s = sandbox();
    const c = s.clone("C", { remote: false, synced: false });
    const enforce = { SQUAD_STATE_TRACKED_ENFORCE: "true" };
    assert.equal(s.run(c, "squad-state-tracked-check", [], enforce).code, 0);
    for (const path of [
      ".squad/decisions.md",
      ".squad/decisions/inbox/a.md",
      ".squad/agents/tank/history.md",
      ".squad/memory/index.json",
      ".squad/identity/now.md",
      ".squad/rai/audit-trail.md",
      ".squad/fact-checker/audit-trail.md",
      ".squad/governance/lockouts.json",
      ".github/workflows/squad-ci.yml",
    ]) {
      mkdirSync(dirname(join(c, path)), { recursive: true });
      writeFileSync(join(c, path), "x\n");
      s.git(c, "add", "-f", path);
      const on = s.run(c, "squad-state-tracked-check", [], enforce);
      assert.equal(on.code, 1, path);
      assert.ok(on.out.includes(path), on.all);
      assert.equal(s.run(c, "squad-state-tracked-check").code, 0, path);
      s.git(c, "rm", "-qf", path);
    }
  });
});
