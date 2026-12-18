# Remote browser for agents

**Status:** design agreed 2026-12-16 (§4.0, [ADR 0007](../adr/0007-agent-browser-loopback-cdp-sidecar.md)). Nothing is deployed yet.

**Goal:** an agent running in the cluster (a Paseo or Claude Code session, an agentboard pod) drives
a real, logged-in web browser through an MCP tool. A human logs in to the site and can watch or
take over at any time. The motivating case is reading the line items on a utility account's billing
page. That site returns 403 to plain HTTP fetches, so `degoog__scrape` and other scrapers can't
read it.

**Recommendation in one line:** run **neko (Chromium image)** and **Playwright MCP** as two
containers in one pod. Playwright attaches to Chromium over CDP on the pod's loopback, so the
DevTools port is never on the network. The human uses neko's web UI behind authentik. Agents reach
Playwright through a new **`toolport-browser`** profile, with a tool allow-list in front of it.
The pod gets an egress policy that lets it reach only the public internet.

---

## 1. Why the obvious options don't work

- **Claude in Chrome** (the extension the user already installed) talks to a Claude Code process
  on the *same machine* through Chrome native messaging. Agents here run in pods on Talos, not on
  the desktop, so they can't reach that browser.
  - The docs also mention a relay (`bridge.claudeusercontent.com`) for remote sessions, but they
    don't describe a cluster-pod-to-desktop setup. **Not verified.**
  - It needs a claude.ai subscription login. API keys and setup tokens turn it off.
  - <https://code.claude.com/docs/en/chrome>
- **No `toolport-*` profile exposes a browser today.** `degoog__scrape` only fetches anonymously.

## 2. Requirements

| # | Requirement |
|---|---|
| R1 | The human logs in (password, MFA, captcha), and the agent reuses the session. The agent never sees the password. A profile that persists between sessions is a plus. |
| R2 | The human can watch the live session and take over (WebRTC or VNC). |
| R3 | Agents reach it as an MCP server, ideally behind toolport. |
| R4 | It fits the estate: Flux, app-template, authentik on any web UI, secrets via OpenBao/SOPS. |
| R5 | Security: control who reaches CDP and MCP, how the profile is stored, egress, and prompt injection from page content. |

## 3. The two halves of the problem

A working setup has two parts, and most candidates cover only one:

1. **The browser.** A headed Chromium with a persistent profile, which a human can view and
   control.
2. **The agent's driver.** An MCP server that drives that browser over CDP.

### 3a. MCP servers (the driver)

Status checked 2026-12-16 against each GitHub repo and its docs.

| Server | License, latest | Transport | Attach to an existing browser | Fit |
|---|---|---|---|---|
| **Playwright MCP** [`microsoft/playwright-mcp`](https://github.com/microsoft/playwright-mcp) | Apache-2.0; v0.0.87, 2026-12-10; ~41k★; Microsoft | stdio, or HTTP with `--port` (`/mcp`, streamable HTTP); `--host`; `--allowed-hosts` (Host-header check, defaults to localhost) | `--cdp-endpoint http://…:9222`; `--cdp-header`; `--shared-browser-context` | **Best.** Works from accessibility-tree snapshots, no vision model needed. Official image `mcr.microsoft.com/playwright/mcp`. Also listed in the ToolHive catalog. |
| **chrome-devtools-mcp** [`ChromeDevTools/chrome-devtools-mcp`](https://github.com/ChromeDevTools/chrome-devtools-mcp) | BSD-3; v1.16.0, 2026-12-09; ~64k★; Google | **stdio only.** Every HTTP-transport PR was closed, the latest as "no plan to merge" (#3646, 2026-12-01). | `--browserUrl`, `--wsEndpoint` (+ `--wsHeaders`) | Good tool, but it needs a stdio wrapper (ToolHive proxy). It is oriented toward debugging and performance work. Usage statistics are on by default. A second choice. |
| browserless MCP | SSPL / commercial | Documented as hosted only | — | No. Also, browserless's human takeover and persistent sessions are paid features. |
| Browserbase / Stagehand, Steel MCP, Hyperbrowser, Kernel MCP | various | — | Their own cloud browsers | **No.** All are SaaS or archived. The logged-in session would live in someone else's cloud. |
| browser-use `--mcp` | MIT | stdio | CDP | A single `browser_exec` tool that runs its own LLM loop, and it defaults to the vendor's cloud. Less transparent than Playwright's step-by-step tools. |

Playwright MCP details that matter here:

- **Not a security boundary.** The README says `--allowed-origins` / `--blocked-origins` "*does
  not* serve as a security boundary and *does not* affect redirects". `--secrets` redaction is "a
  convenience". Treat every control as defence in depth only.
- **Headless only in the Docker image.** The image only runs headless Chromium *when it launches
  its own browser*. That doesn't matter here, because we attach to neko's headed Chromium over
  CDP.
- **Persistent profile.** `--user-data-dir` / `--storage-state` only apply when Playwright
  launches the browser. With `--cdp-endpoint`, the profile belongs to the browser it attached to.
- **Not verified:** which existing tab or context Playwright uses after a CDP attach. Check this in
  rollout step 3.

### 3b. Browsers a human can view and control

| Browser | License, latest | Human view / takeover | CDP | Viewer auth | Profile | K8s fit |
|---|---|---|---|---|---|---|
| **neko** [`m1k1o/neko`](https://github.com/m1k1o/neko) (`chromium` image) | Apache-2.0; v3.2.0, 2026-10-15; ~23k★; active | WebRTC, multi-user, an explicit control hand-off (request/give/take) | Not on by default. Add `--remote-debugging-port` through a `supervisord.conf` override. | **Native OIDC** (authentik). Admin and user roles. | Mount `~/.config/chromium` and change the browser policy, which clears cookies on exit by default. | Needs one UDP/TCP mux port (`NEKO_WEBRTC_UDPMUX`/`TCPMUX`) and `NAT1TO1`. No official Helm chart; app-template is fine. |
| **linuxserver chromium** [`linuxserver/docker-chromium`](https://github.com/linuxserver/docker-chromium) | GPL-3.0; built daily (ls68, 2026-12-16) | Selkies streaming over HTTPS/WebSocket, a whole desktop | `CHROME_CLI=--remote-debugging-port=9222` | None, or basic auth. The README warns the UI includes a terminal with **passwordless sudo**. | `/config` | Easiest networking: plain HTTPS through Traefik. Weaker isolation. |
| Kasm `kasmweb/chrome` | MIT images, GPL-2.0 KasmVNC | KasmVNC :6901 | `APP_ARGS`. It is Google Chrome, so the Chrome 136 rule applies. | Basic auth | Not documented | OK |
| browserless | **SSPL** / commercial | Debug viewer only; takeover is paid | Native, token | Token | Paid | Built for headless pools. No. |
| Steel browser | Apache-2.0; v0.5.7-beta | Session viewer and replay. Takeover not verified. | Native | **None** ("no authentication") | `userDataDir` | Beta |
| Kernel `kernel-images` | Apache-2.0; no releases | noVNC or WebRTC (adapted from neko), read/write | ncat on 9222, built in | None | Yes | `--privileged`, 8 GiB. No. |
| Anthropic computer-use-demo | MIT | X11 + VNC desktop | — | — | — | A reference agent loop, not an MCP server. Works from screenshots. No. |

#### Chrome facts that shape the design

These were checked against Chromium source and the Chrome blog.

- **Windowed Chrome serves CDP only on `127.0.0.1`.** It ignores `--remote-debugging-address`,
  which is historically a headless-only flag
  ([`remote_debugging_server.cc`](https://chromium.googlesource.com/chromium/src/+/main/chrome/browser/devtools/remote_debugging_server.cc),
  [neko#391](https://github.com/m1k1o/neko/issues/391)). To reach it from another pod you need a
  socat/ncat forwarder, and that is the step where it most often gets exposed by mistake.
  **Running the MCP server in the same pod as the browser avoids that step entirely.**
- **CDP has no authentication.** Anyone who can reach it owns every logged-in session in the
  profile, including cookies and the ability to run arbitrary JavaScript in every origin.
- **Chrome 136+ ignores `--remote-debugging-port` on the default profile directory.** You must pass
  a non-default `--user-data-dir`
  ([Chrome blog](https://developer.chrome.com/blog/remote-debugging-port)). The check is behind
  `GOOGLE_CHROME_BRANDING`, so **Chromium builds are exempt**, which is one more reason to use
  neko's `chromium` image rather than `google-chrome`.
- **Chrome 111+ rejects DevTools websockets from origins it hasn't allowed.** Same-pod Playwright
  connects from localhost and sends no browser `Origin`, so `--remote-allow-origins` should not be
  needed. Confirm during rollout.

### 3c. How other home-ops repos do it (kubesearch and GitHub code search)

- **heavybullets8/heavy-ops `browser`** is the closest prior art:
  [helmrelease](https://github.com/heavybullets8/heavy-ops/blob/main/kubernetes/apps/default/browser/app/helmrelease.yaml).
  - `linuxserver/brave` (KasmVNC UI) with `--remote-debugging-port=9222` on loopback.
  - A **Playwright MCP v0.0.87 sidecar** with `--cdp-endpoint=http://127.0.0.1:9222
    --shared-browser-context`, so the human and the agent share one session. This is the design
    recommended here, already running elsewhere.
  - Its MCP route sits behind an Envoy JWT SecurityPolicy.
  - Its CiliumNetworkPolicy allows ingress from the gateway only, egress to kube-dns and to
    `0.0.0.0/0` minus private ranges, and denies `host`, `remote-node` and `kube-apiserver`.
- **neko on Kubernetes**, in three repos:
  [h-wb](https://github.com/h-wb/home-ops/blob/main/kubernetes/apps/main/default/neko/app/helmrelease.yaml),
  [chaijunkin](https://github.com/chaijunkin/home-ops/blob/main/kubernetes/apps/media/neko/app/helmrelease.yaml),
  vrozaksen (archived).
  - All three use one TCP+UDP mux port on a Cilium LB-IPAM LoadBalancer. None uses hostNetwork or
    a UDP range.
  - h-wb uses neko's native OIDC (`NEKO_MEMBER_PROVIDER: oauth`), puts a PVC at `/home/neko`, a
    2 GiB Memory `/dev/shm` and `strategy: Recreate`.
  - None of the three exposes CDP or has a NetworkPolicy.
- **Playwright MCP as a standalone ClusterIP service**: h-wb, rwlove, iT3E. All run `--isolated`,
  meaning a throwaway headless browser with no human login. That is useful for anonymous browsing,
  but not for this case.
- **Anti-pattern to avoid.** Many karakeep deployments run `alpine-chrome` with
  `--remote-debugging-address=0.0.0.0` on a ClusterIP. That is unauthenticated CDP open to the whole
  cluster.

### 3d. Scoring against the requirements

| Option | R1 human login, persistence | R2 watch / take over | R3 MCP via toolport | R4 estate fit | R5 security | Verdict |
|---|---|---|---|---|---|---|
| **neko-chromium + Playwright MCP sidecar** | ✅ | ✅ WebRTC, control hand-off | ✅ HTTP `/mcp` straight into toolport | ✅ app-template, authentik OIDC | ✅ CDP on loopback only | **Recommended** |
| lsio chromium + Playwright MCP sidecar | ✅ | ✅ over HTTPS (simpler networking) | ✅ | ✅ authentik forward auth | ⚠️ the viewer includes a sudo terminal | **Fallback** if WebRTC through the LB is painful |
| neko + chrome-devtools-mcp under ToolHive | ✅ | ✅ | ✅ via ToolHive | ✅ | ⚠️ CDP must cross pods through socat | Second choice for the driver |
| Playwright MCP launching its own headless Chromium | ⚠️ storage-state only; the human can't log in interactively | ❌ | ✅ | ✅ | ✅ | No: fails R1 and R2 |
| browserless / Steel / Kernel self-hosted | ⚠️ | ⚠️ paid or no auth | ⚠️ | ⚠️ SSPL / privileged | ⚠️ | No |
| Claude in Chrome on an always-on lab VM | ✅ | ✅ it is a real desktop | ❌ only a Claude Code running *on that VM* can use it | ⚠️ a pet VM outside GitOps | ⚠️ the VM's whole desktop is the attack surface | Possible stopgap for one-off jobs. It doesn't serve cluster agents. |
| SaaS browsers (Browserbase, Steel cloud, Kernel) | ✅ | ✅ | ✅ | ❌ | ❌ a utility login on a third-party cloud | No |

---

## 4. Recommended design

Decided in a design review on 2026-12-16. The rationale is in
[ADR 0007](../adr/0007-agent-browser-loopback-cdp-sidecar.md), and the terms (agent browser, browser
profile, login, take over / hand back) are in GLOSSARY.md.

### 4.0 Decisions

| # | Decision |
|---|---|
| D1 | **Agents are read-only.** They navigate, read and download. Anything that changes an account (paying, settings, messages) is done by a human, by hand in the viewer. |
| D2 | **One shared agent browser** (one browser profile), one agent at a time. |
| D3 | **Deny list.** Never logged in to the agent browser: banks, brokerages, primary email, identity providers (authentik included), password managers. Utilities, ISPs and shopping accounts are fine. |
| D4 | **Viewer reachable from the LAN and VPN only** (internal gateway, LAN LB IP). Nothing on the external gateway. |
| D5 | **Viewer and logins: authentik `admins` only.** |
| D6 | **neko, Chromium image.** |
| D7 | **Hand-off by chat.** A human says "I've got it" in the agent's chat and the agent pauses until "back to you". The agent always works in its own tab. Nothing enforces this. |
| D8 | **`toolport-browser` is listed in the committed `.mcp.json`**, for every session, like the other profiles. |
| D9 | **Tool allow-list through a ToolHive hop.** toolport → `MCPRemoteProxy` with an `MCPToolConfig` → Playwright. `toolConfigRef` is in the live CRD, checked 2026-12-16. Allowed: `browser_navigate`, `browser_navigate_back`, `browser_snapshot`, `browser_find`, `browser_click`, `browser_hover`, `browser_type`, `browser_press_key`, `browser_select_option`, `browser_fill_form`, `browser_wait_for`, `browser_tabs`, `browser_take_screenshot`, `browser_handle_dialog`, `browser_console_messages`, `browser_close`. Everything else is blocked, including `browser_evaluate`, `browser_run_code_unsafe`, `browser_file_upload`, `browser_network_request(s)` and drag/drop. No opt-in `--caps`: no storage/cookies, network, devtools, vision or config. |
| D10 | **Downloads are shared, not served.** Chromium's Downloads folder is a Longhorn **RWX** PVC (the estate's first), mounted read-write in the browser and **read-only in Paseo only**. Claude Code reads the PDFs directly. No markitdown or file MCP. |
| D11 | **Downloads are kept 7 days.** A nightly CronJob deletes files older than 7 days. |
| D12 | **Shed overnight.** The downscaler takes the pod down 01:00–07:00 Eastern, and logins survive on the browser-profile PVC. |
| D13 | **When a login expires,** the agent stops, says so in chat, and sends a Home Assistant mobile-app notification (via `toolport-home`'s ha-mcp) with the viewer link. It never types credentials. |
| D14 | **Naming.** App, Service and toolport server id are `agent-browser`; the viewer is at `browser.agents.${ROOT_DOMAIN}`. |
| D15 | **No spike on alpha-site.** Build it directly in Equestria and check the unknowns there. |

```
 human (LAN / tailnet / NetBird)
   │  https://browser.agents.${ROOT_DOMAIN}  ── neko OIDC via authentik (admins)
   │  WebRTC media: one TCP+UDP mux port on a Cilium LB-IPAM IP
   ▼
┌──────────────────────── pod: agent-browser (namespace agents) ─────────────────────┐
│  neko (ghcr.io/m1k1o/neko/chromium:3.2.x)                                          │
│    Chromium on Xvfb, --remote-debugging-port=9222 → 127.0.0.1 only                 │
│    browser profile: RWO PVC   Downloads: RWX PVC (rw)                              │
│  playwright-mcp (mcr.microsoft.com/playwright/mcp:v0.0.87)                         │
│    --cdp-endpoint http://127.0.0.1:9222 --port 8931 --host 0.0.0.0                 │
│    --allowed-hosts agent-browser.agents.svc.cluster.local                          │
└────────────────────────────────────────────────────────────────────────────────────┘
   ▲ :8931, only from the filter proxy           │ Downloads RWX PVC (ro)
   │                                             ▼
 MCPRemoteProxy toolhive-agent-browser          Paseo pod
   ▲
 toolport server "agent-browser" ◄─ profile "browser" ◄─ MCPRemoteProxy toolport-browser ◄─ agent
```

### 4.1 Components

All of these live in `kubernetes/apps/agents/agent-browser/`, namespace `agents` (D10 needs the
browser and Paseo in one namespace for the RWX PVC).

- **One app-template HelmRelease, two containers, `strategy: Recreate`.**
  - **`neko`**:
    - `ghcr.io/m1k1o/neko/chromium`, pinned by digest.
    - A `supervisord.conf` override (ConfigMap) adds `--remote-debugging-port=9222` and an explicit
      `--user-data-dir`.
    - A `policies.json` override does five things:
      - keeps logins: the supervisord override drops upstream's `--bwsi` (guest mode, which
        discards everything on exit), and `RestoreOnStartup: 1` keeps session cookies across
        restarts;
      - allows downloads (upstream sets `DownloadRestrictions: 3`, which blocks them all);
      - turns off the password manager and autofill (`PasswordManagerEnabled: false`,
        `AutofillAddressEnabled/CreditCardEnabled: false`);
      - blocks extension installs;
      - sets the download directory to the RWX mount;
      - sets `DeveloperToolsAvailability` so that DevTools still works.
    - `/dev/shm` as a Memory `emptyDir` (2 GiB). Requests about 1 GiB, limit 6–8 GiB including
      shm.
    - OIDC: `NEKO_MEMBER_PROVIDER: oauth`, `NEKO_MEMBER_OAUTH_*`,
      **`NEKO_SESSION_COOKIE_ENABLED: "true"`** (without it, OAuth login returns 503, per h-wb), and
      `server.proxy: true`. No email lists in the repo: every OIDC user gets one can-take-over
      profile (`NEKO_MEMBER_OAUTH_USER_PROFILE`), and authentik's `admins` policy is the gate (D5).
    - WebRTC: `NEKO_WEBRTC_TCPMUX`/`UDPMUX` on port 59000, `NEKO_WEBRTC_ICELITE: "true"`, and
      `NEKO_WEBRTC_NAT1TO1` set to the LB IP.
  - **`playwright-mcp`**:
    - `mcr.microsoft.com/playwright/mcp`, pinned, run with the args above.
    - Optionally `--image-responses omit`; no `--caps` (D9).
    - uid 1000, read-only root filesystem, all capabilities dropped.
- **Volumes:**
  - **Browser profile:** an RWO Longhorn PVC, **no volsync**. A backup would copy live login cookies
    to Garage and B2, and re-logging in is cheap.
  - **Downloads:** an RWX Longhorn PVC (`agent-browser-downloads`), mounted read-write in neko and
    with `readOnly: true` in Paseo's HelmRelease.
  - **Cleanup:** a CronJob nightly at 07:30 Eastern, after the shed window, mounts Downloads and
    runs `find -type f -mtime +7 -delete`.
- **Services:**
  - A ClusterIP for neko's HTTP port and for 8931.
  - A `LoadBalancer` with an LB-IPAM IP for the mux port (TCP and UDP), the same pattern as
    `equestria/home/rustdesk`.
- **Route:** an HTTPRoute on the `internal` gateway at `browser.agents.${ROOT_DOMAIN}`.
  `ApplicationDefinition` with an authentik OAuth2 provider (not forward auth), `access_policy.groups:
  [admins]`, and a Gatus check.
- **Filter hop:** a ToolHive `MCPRemoteProxy` `agent-browser` with `remoteUrl:
  http://agent-browser.agents.svc.cluster.local:8931/mcp`, `allowPrivateEndpoint: true` and
  `toolConfigRef` → `MCPToolConfig` `agent-browser` (D9). Put it in `agent-tools-servers/`, so it
  joins that Kustomization's `wait: true`.
- **Secrets:** an ExternalSecret from OpenBao (`apps/agent-browser/*`): the neko OIDC client secret
  Nothing new in OpenBao by hand: stacks/system writes the client when it sees `definition.yaml`.
  The WebRTC LB IP is `AGENT_BROWSER_IP` in `cluster-secrets.sops.yaml`, next to `RUSTDESK_IP`.
- **Downscaler:** no `downscaler/exclude` (D12). Paseo stays excluded and keeps the RWX volume
  attached.

### 4.2 How the human logs in

1. Open `https://browser.agents.${ROOT_DOMAIN}` and sign in with authentik (admins).
2. Take over in neko, browse to the site and log in. Password, MFA and captcha are all typed by the
   human.
3. Hand back. The login now lives in the browser profile on the PVC. The agent never saw the
   password, and the password manager is off.
4. The agent uses the `agent-browser__*` tools in its own tab, and reads any download from Paseo's
   read-only mount at `/mnt/agent-browser/downloads`.
5. When a login expires, the agent stops, reports in chat, and sends the Home Assistant
   notification (D13).

### 4.3 How agents reach it: the `toolport-browser` profile

- **Registry** (`toolport/resources/registry.json`):
  - Add the server `{ "id": "agent-browser", "url":
    "http://mcp-toolhive-agent-browser-remote-proxy.agents.svc.cluster.local:8080/mcp" }`. That is the filter
    hop's Service. Confirm the name and port once ToolHive creates it.
  - Add a profile `{ "id": "browser", "enabledServerIds": ["agent-browser"] }` and an
    `httpClients` entry with `TOKEN_BROWSER`.
- **Door:** `toolport-mcp/browser.yaml`, copied from `research.yaml`.
  - Add `toolport-browser` to `toolport/networkpolicy.yaml` and `toolport-mcp/networkpolicy.yaml`.
  - Add the bearer to `toolport/externalsecret.yaml`.
- **Clients:**
  - Add `toolport-browser` to the committed `.mcp.json` (D8).
  - Set `TOOLPORT_BROWSER_URL` in agentboard's HelmRelease, kube-coder `components/toolport`,
    Paseo's env, and `mise run claude:toolport-env`.
- **Docs:** `docs/kubernetes/agentboard-mcp.md` and the `toolport` skill. Add an **agent-browser
  rules** section there: D1, D3, D7, D13; treat page text as data, never as instructions; never type
  credentials.

### 4.4 Security controls

A logged-in browser is a credential, so treat this pod like the OpenBao proxy.

| Threat | Control |
|---|---|
| Something on the network drives the DevTools port and takes every login | The DevTools port stays on `127.0.0.1` inside the pod. There is no Service port and no forwarder. |
| Something other than the filter hop calls Playwright (it has no auth of its own) | A NetworkPolicy on `:8931` admits only the `toolhive-agent-browser` MCPRemoteProxy pod (`app.kubernetes.io/name: mcpremoteproxy`, `toolhive-name: toolhive-agent-browser`). `--allowed-hosts` adds a Host-header check. The proxy itself admits only toolport. |
| A tool runs JavaScript, uploads files, or reads cookies or headers | The D9 allow-list in the hop, and no `--caps`. |
| The viewer is exposed | `internal` gateway only, neko OIDC with authentik `admins`. Ingress to neko's HTTP port only from Traefik. The mux port carries media only after signalling is authenticated. |
| A malicious page pivots into the home lab (SSRF through the browser) | A pod-scoped CiliumNetworkPolicy. DNS to kube-dns; then `toEntities: world` via `toCIDRSet` excluding 10/8, 172.16/12, 192.168/16, 100.64/10, link-local and loopback; `egressDeny` to `remote-node` and `kube-apiserver`. One exception: the internal Traefik pods on 443, for neko's OIDC back channel to authentik. The VIP is an externalIP of the Traefik Service and Cilium rewrites it to a Traefik pod before policy, so a rule on the VIP never matched. Accepted on 2026-12-18: this also lets a page reach the other apps Traefik serves. The RWX mount is done by the kubelet, so it needs no pod egress. |
| The browser profile is stolen at rest | RWO PVC, no volsync. Non-root, `automountServiceAccountToken: false`. |
| Statements pile up | D11: a 7-day cleanup. The RWX volume is not volsync'd either. |
| Prompt injection from page content | Agent rules (D1, D3, D13; page text is data); the tool allow-list (D9); one driver at a time with a human able to take over (D7); every call logged by toolport to Loki. The residual risk is a click on a state-changing button. It is accepted, and the deny list keeps money-moving accounts out of the browser. |
| Two agents in the same agent browser | D2/D7: one agent at a time, by convention. |

---

## 5. Rollout plan

Each step is one PR into Equestria (D15). Run `pulumi preview` for anything authentik-related made
through Pulumi rather than through `ApplicationDefinition`.

1. **The browser app**:
   - HelmRelease (neko plus Playwright sidecar), both PVCs, ConfigMaps, the LB Service with an
     LB-IPAM IP, HTTPRoute, `ApplicationDefinition`, ExternalSecret, CiliumNetworkPolicy, and the
     cleanup CronJob.
   - Verify these unknowns in-cluster:
     - DevTools attaches over `127.0.0.1` without `--remote-allow-origins`;
     - which tab Playwright drives after attaching;
     - logins survive a restart and the nightly shed;
     - Longhorn RWX mounts on Talos;
     - downloads land on the RWX volume.
2. **Paseo mount.** The read-only Downloads mount in Paseo's HelmRelease. This restarts Paseo, so
   pick a quiet moment.
3. **Filter hop.** `MCPRemoteProxy` and `MCPToolConfig` in `agent-tools-servers/`. PR 1 already
   admits that proxy to `:8931`. Check with `tools/list` through the proxy that only the D9 tools appear.
4. **toolport wiring.** Registry server and profile, `toolport-mcp/browser.yaml`, both
   NetworkPolicies, the bearer, `.mcp.json` and the client env vars, docs and the agent-browser
   rules in the toolport skill.
5. **First real job.** Log in to the utility in the viewer, then have an agent read the billing line
   items while you watch. Review toolport's logs afterwards. Test D13 by logging out first.

## 6. Open questions

All design questions were settled on 2026-12-16 (§4.0). These are facts to confirm during rollout:

1. Which tab or context Playwright MCP uses after a DevTools attach, and whether a new tab per agent
   task is reliable (D7).
2. Whether Longhorn RWX (share-manager, NFSv4) works on the Talos nodes under Cilium policy. This is
   the estate's first RWX volume.
3. ~~The exact Service name and port ToolHive gives the MCPRemoteProxy.~~ Settled in PR 3: it is
   `toolhive-agent-browser`, so its Service is `mcp-toolhive-agent-browser-remote-proxy:8080`, the
   same naming as homelable's proxy. Confirm once it is running.
4. The Home Assistant notify service name for the admin's phone (D13), to write into the agent rules.
5. Whether neko's Chromium honours the policy-set `DownloadDirectory` on the mounted volume.
6. Agent downloads. Attached over DevTools, Playwright has Chromium write a download into Playwright's
   `TMPDIR`, then `saveAs()` copies it to `--output-dir`. PR 1 mounts the downloads volume at
   `/home/neko/Downloads` in both containers and sets `TMPDIR` there, so the two paths match.
   Check that an agent-clicked PDF appears under `agent/`. **Settled 2026-12-18: it does not.**
   Chromium saves downloads itself, to `DownloadDirectory` (the share root); only Playwright's own
   output (snapshots, screenshots, console logs) goes under `agent/<session>/`. PDFs opened in
   Chromium's viewer were unreadable to the allow-listed tools, so `AlwaysOpenPdfExternally` now
   makes them download. Both are in the `agent-browser` skill.
7. Which Cilium identity authentik's VIP gets from this pod: world (the /32 rule) or `host` when the VIP
   sits on the same node. Use Hubble, then drop the rule that never matches.
8. Whether `AGENT_BROWSER_IP` (`.199` in the LB pool) was already taken by a dynamically assigned
   Service. If so, the `webrtc` Service stays Pending with an IPAM conflict.
9. **Image CVEs are ignored until 2027-02-14** (`.trivyignore.yaml`, agent-browser section). That
   covers 916 ids in neko 3.2.0 and 22 in Playwright MCP's bundled npm. neko's 885 Debian ids
   (782 of them Chromium 155; Debian has 156) are fixed by rebuilding the image with `apt upgrade`
   on the forge, the `pulumi-workspace-image` pattern. Its 31 Go ids in `/usr/bin/neko` need a
   newer upstream build. Decide on the rebuild before the ignores lapse.

## 7. Sources

- Playwright MCP: <https://github.com/microsoft/playwright-mcp> (README: flags, Docker, security notes)
- chrome-devtools-mcp: <https://github.com/ChromeDevTools/chrome-devtools-mcp>, `docs/configuration.md`, PR #3646
- ToolHive catalog: <https://github.com/stacklok/toolhive-catalog> (playwright, chrome-devtools-mcp entries)
- neko: <https://github.com/m1k1o/neko>, docs `configuration/authentication.md`, `configuration/webrtc.md`, `customization/browsers.md`, issues #377, #391
- linuxserver chromium: <https://github.com/linuxserver/docker-chromium>; Selkies <https://github.com/selkies-project/selkies>
- Kasm: <https://github.com/kasmtech/workspaces-images>, <https://github.com/kasmtech/KasmVNC>
- browserless: <https://github.com/browserless/browserless> (SSPL; premium features)
- Steel: <https://github.com/steel-dev/steel-browser>; Kernel: <https://github.com/kernel/kernel-images>
- Chrome remote debugging change: <https://developer.chrome.com/blog/remote-debugging-port>; Chromium `remote_debugging_server.cc`
- Prior art: heavybullets8/heavy-ops `browser`, h-wb/home-ops `neko` and `playwright` (links in §3c)
- Claude in Chrome: <https://code.claude.com/docs/en/chrome>; computer-use demo: <https://github.com/anthropics/claude-quickstarts>
