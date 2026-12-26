---
name: paseo-relocate
description: "Survive your own restart in Paseo: save state, arm a wake-up message, move the Paseo pod to another node, then continue by yourself. Use before draining, rebooting or upgrading the node Paseo runs on, before deleting or rolling the paseo pod or daemon, or when woken by a RELOCATE message."
---

# Moving Paseo without losing the thread

Paseo's daemon and every agent run in one pod (`agents/paseo`). Restarting it
ends your turn. Your conversation survives, because `/home/paseo` is a
persistent volume, but nothing starts you again unless you arranged it.

| Mechanism | What it covers | Limits |
| --- | --- | --- |
| **Defer** (`defer_schedule_message`) | You, on a planned move. The queue is on disk; a message that came due while the daemon was down is sent about 15 s after it returns. | Plugin; one message to yourself, sent only when you are idle. |
| **Heartbeat** (`create_heartbeat`) | Fallback without Defer. | A slot missed while down is **skipped**, not run late, so never use a one-time cron. A slot that hits a busy agent counts against `maxRuns`. |
| **Restart recovery** (`agents.resumeOnStartup`) | Agents that were mid-turn, on any restart, planned or not. | Off by default. Skips idle agents, including ones waiting on background work. |

A restart usually takes 1 to 3 minutes. Arm the wake-up for 5.

## Before the move

1. **Get the user's OK**, unless they already gave it for this restart. It
   stops every agent on the host, not only you.
2. **Check who else is working**: `list_agents` with `statuses: ["running"]`.
   Name them to the user. Wait for your own subagents and background commands
   to finish: they die with the pod and are not resumed.
3. **Find your node.** `hostname` is the pod name; read `spec.nodeName` from
   that pod in namespace `agents`.
4. **Save what the restart would destroy.** `/tmp` is wiped, including anything
   under `$PASEO_THREAD_STORAGE`. `/home/paseo` and `/workspace` survive.
   Commit work in progress to a branch. Do not copy credentials out of `/tmp`:
   the home volume is backed up. Write down how to recreate them.
5. **Write the handoff** to `~/.paseo/relocate/$PASEO_AGENT_ID.md`:
   - the old pod name and node, and the time;
   - what is done, and how it was verified;
   - the next steps as exact commands, and what the user approved, in their words;
   - live state that must be undone, such as a cordoned node;
   - anything from `/tmp` to recreate.
6. **Cordon the node** if the point is to leave it. Otherwise the scheduler may
   put the pod straight back.
7. **Arm the wake-up**: `defer_schedule_message` with
   `trigger: {"kind": "after", "ms": 300000}` and this text:

   > RELOCATE: the Paseo pod was restarted on purpose. Load the paseo-relocate
   > skill, read ~/.paseo/relocate/<agent id>.md, and follow "After the move".

   Confirm it with `defer_list_messages`. If Defer is missing, use
   `create_heartbeat` with cron `*/5 * * * *`, `maxRuns: 6`, `expiresIn: "1h"`.
   **Do not restart anything until a wake-up is confirmed.**

## The move

8. Tell the user what is about to happen, when you will be back, and that
   sending "continue" works if you are not.
9. As the **last tool call of the turn**, delete the paseo pod. Then end the
   turn; start nothing else.

**Never drain Paseo's own node from Paseo.** The drain evicts the pod running
it and stops halfway. Move first, then drain from the new node.

## After the move

1. Compare `hostname` with the old pod name in the handoff. If it is the same
   pod, the move did not happen: find out why before trying again.
2. Check that the new pod is on a different node, if that was the goal.
3. Delete the fallback heartbeat, if you armed one.
4. Recreate what was in `/tmp`.
5. **Check live state before repeating any step.** The last command before the
   restart may have finished without you seeing its result.
6. Continue from the handoff, within what the user approved. The wake-up is a
   timer, not a new approval.
7. When the job is done, undo the temporary state (uncordon the node), delete
   the handoff file and report.

## Unplanned restarts

Restart recovery is the only thing that covers these. It is a daemon setting on
the home volume, not in git, and changing it needs the user's OK:

```bash
paseo daemon config get agents.resumeOnStartup
paseo daemon config set agents.resumeOnStartup true
paseo daemon config set agents.resumePrompt "The Paseo daemon restarted while you were working. Check what already finished before repeating any step, then continue."
paseo daemon reload
```

With it on, a planned move may wake you twice: once from recovery if you were
still mid-turn, and once from Defer. If the handoff file is gone, the job is
already finished; say so and stop.
