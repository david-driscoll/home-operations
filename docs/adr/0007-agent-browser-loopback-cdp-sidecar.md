---
status: accepted
---

# One shared agent browser, driven by a Playwright sidecar over loopback DevTools

Agents in the cluster need to read sites that refuse scripted HTTP fetches and need a login, such as
a utility's billing page. A human must create those logins (password, MFA, captcha) and be able to
watch and take over; agents must never handle credentials. We decided to run one shared **agent
browser** (GLOSSARY.md): one `agent-browser` pod in the `agents` namespace with two containers.

- **neko** (Chromium image) gives the human a WebRTC viewer behind authentik OIDC (`admins` only).
- **Playwright MCP** drives that same Chromium over the DevTools protocol on the pod's own
  `127.0.0.1:9222`.

Agents reach Playwright only through toolport's `toolport-browser` profile. Between the two sits a
ToolHive `MCPRemoteProxy` whose `MCPToolConfig` allow-list removes every tool that runs JavaScript,
uploads files, or reads cookies, storage or request headers. Agents are read-only by rule: a human
does anything that changes an account, by hand in the viewer.

## Considered options

- **A separate MCP pod (or ToolHive MCPServer) attached to the browser over the network.**
  Rejected for two reasons:
  - Windowed Chrome serves DevTools only on loopback, so it would need a socat/ncat forwarder.
  - The DevTools protocol has no authentication, so that port would hand every login to anything
    that can reach it. This is the exposure seen in many home-ops karakeep deployments.
  - Keeping the driver in the browser's pod means the DevTools port never exists on the network.
- **Playwright MCP launching its own headless browser.** Rejected: a human can't log in to it or
  watch it, and the only way to carry logins over is to hand the agent the stored state.
- **Claude in Chrome on a desktop or lab VM.** Rejected: only a Claude Code process on that same
  machine can drive it, so cluster agents can't.
- **linuxserver Chromium/Brave with KasmVNC/Selkies** (heavybullets8/heavy-ops runs this shape).
  Its networking is simpler, but it has no real authentication of its own and its viewer includes a
  passwordless-sudo terminal.
- **Hosted browsers (Browserbase, Steel cloud, Kernel) and browserless.** Rejected:
  - With a hosted browser, the logins would live in a vendor's cloud.
  - browserless is SSPL, and its human takeover is a paid feature.
- **One browser per site or per sensitivity tier.** Deferred. One shared browser profile is
  simpler. Containment comes from a deny list instead: never banks, brokerages, primary email,
  identity providers or password managers.

## Consequences

- **The browser profile is a credential store.** Its PVC is not backed up by volsync, and losing it
  only costs a re-login. The pod's egress is the public internet only: no LAN, nodes or kube-apiserver.
- **Agents can still click anything.** The allow-list keeps `click`, `type` and `fill_form`, so
  "read-only" is partly a rule plus a human watching. Toolport logs every call.
- **toolport-browser is listed in every session's committed `.mcp.json`.** This was chosen for
  convenience, so the tool allow-list and the deny list carry more of the weight.
- **One driver at a time.** The human and an agent can both send input, and neko can't see the
  agent's DevTools input. The hand-off is a chat convention, and the agent works in its own tab.
- **Downloads go to a Longhorn RWX volume** (the estate's first), mounted read-only in Paseo. A
  nightly CronJob deletes files older than 7 days.
- **The pod is shed 01:00–07:00 by the downscaler.** Logins survive the restart on the PVC.
- **When a login expires, the agent stops.** It reports in chat and sends a Home Assistant
  mobile-app notification through toolport-home. It never types credentials.
