# Alternatives to toolport + ToolHive for in-cluster MCP

**Status:** option A, decided and carried out 2026-12-22. Kept for the reasoning; how it runs now
is in [agentboard-mcp.md](../kubernetes/agentboard-mcp.md).

**What the trial showed** (research, one day on `toolport-research-next` instead of a week):

- Same tools as toolport for the same backends, and real calls to all four worked.
- Names are `<metadata.name>_<tool>`, original spelling kept. No 64-character limit in practice:
  a 68-character Claude Code tool name loads and runs.
- Code mode ran three parallel calls plus a fourth in 2.2 s.
- An open client session survived deleting the vMCP pod, and deleting a backend's server and
  proxy pods together.
- Mixing protocol revisions on a stdio backend breaks strict SDKs (nuget), so toolport was scaled
  to zero in the same change that moved the backends.

**Goal:** decide whether to keep the two-layer MCP setup in `agents` (ToolHive operator as the
runtime, toolport as the aggregation gateway), simplify it, or replace one or both layers.

**Recommendation in one line:** drop **toolport** and let **ToolHive's own VirtualMCPServer** be the
per-profile gateway, with the backends grouped straight into each profile's `MCPGroup`. Claude Code's
built-in tool search does the lazy discovery. Turn on the vMCP optimizer only after
[#6089](https://github.com/stacklok/toolhive/issues/6089) is fixed. Prove it on one profile first.
**agentgateway** in front of ToolHive's `MCPServer` pods is the fallback if vMCP's session handling
lets us down. 1mcp doesn't fit.

---

## 1. The setup today, and what hurt

Each profile goes through three hops: `VirtualMCPServer` (OAuth door) → `MCPRemoteProxy` (adds the
profile's bearer) → **toolport** (one pod, profile chosen by bearer) → the backend's ToolHive proxy.
Each profile costs five CRs (`kubernetes/apps/agents/toolport-mcp/kustomization.yaml` explains
why). There are 33 backends in seven profiles, and no backend is in more than one profile
(`toolport/resources/registry.json`).

Faults found on 2026-12-17 (they are being fixed in another session):

| # | Fault | Which layer causes it |
|---|---|---|
| F1 | Adding a profile means deleting the `CreatedOnce` client-token Secret so it is minted again. Until then the HelmRelease retries for about 90 minutes. | toolport's bearer-per-profile model |
| F2 | After the new tokens are minted, every existing profile answers 401, because the operator reverts Reloader's env-var rollout on the proxies. | ToolHive operator against Reloader |
| F3 | A backend session that answers 404 is never initialized again, so a watchdog sidecar restarts the pod. | toolport (but see §5.2: the code says otherwise) |
| F4 | A remote proxy pins the pod IP and sends it as `Host`, and backends that check the Host header answer 403. | ToolHive transparent proxy |
| F5 | One 1Gi pod has been OOMKilled, and a restart drops every profile's sessions. | toolport (no replicas, no shared store) |
| F6 | Five CRs and three hops per profile. | the pairing of the two layers |

## 2. Requirements and weights

The weights are **my judgement**. Change them and the ranking in §4 can move.

| # | Requirement | Weight | Why this weight |
|---|---|---|---|
| R1 | Lazy or searchable discovery, scoped per profile | 15 | Still matters, but less than it did: see §3 |
| R2 | Headless on Kubernetes, configured from git; no DB or UI clicks | 15 | Flux is how this estate runs |
| R3 | OAuth to authentik for off-cluster clients, simple access in-cluster, Claude Code works | 15 | Required to use it at all |
| R4 | Runs stdio servers or bridges them; proxies remote HTTP with per-backend credentials | 10 | ToolHive already does this well |
| R5 | Recovers when a backend restarts; survives a gateway restart or runs replicas | 15 | Behind F3 and F5 |
| R6 | Credential rotation without manual steps | 5 | Behind F1 and F2 |
| R7 | Tool allow-lists, audit, metrics | 5 | Most candidates have these |
| R8 | Project health; nothing needed held back for a paid tier | 10 | toolport's bus factor is 1 |
| R9 | Migration effort | 10 | |

## 3. What changes R1: Claude Code already defers MCP tools

Claude Code's tool search is **on by default**. "Only tool names and server instructions load at
session start". Schemas load through `ToolSearch` on demand
(<https://code.claude.com/docs/en/mcp#scale-with-mcp-tool-search>, checked 2026-12-17).

- **What this changes.** For Claude Code, a plain aggregator that lists every tool no longer fills
  the context with schemas. What remains is the list of names: about 1,200 names, roughly 12–18K
  tokens if every profile is connected. That number is an estimate, not a measurement. Per-profile
  servers keep it smaller.
- **What gateway-side lazy discovery still adds:**
  - other clients that may not defer (Codex, OpenCode under Paseo; see open question Q2);
  - toolport's `run_script` code mode and `fetch_result`, which keep large results out of context.
- **How R1 is scored below.** "Relies on the client's tool search" gets 1 of 3, not 0.

## 4. Comparison

Each candidate was checked on 2026-12-17 against its repo, docs and source (shallow clones),
plus `gh` for release, star and archive data. Scores are 0–3 per requirement, weighted as in §2,
out of 100. The sources are in §8. **UNCONFIRMED** marks what docs or source did not settle.

### 4a. Candidates that could do the job

| Candidate | R1 discovery | R2 GitOps | R3 authentik OAuth | R4 stdio + remote | R5 sessions | R6 | R7 | R8 health | R9 migration | **Score** | Replaces |
|---|---|---|---|---|---|---|---|---|---|---|---|
| **ToolHive alone** (vMCP per profile) | 2: optimizer `find_tool`/`call_tool` + Starlark code mode, but #6089, and it needs an embedding server | 3: CRDs, Redis only | 3: works today | 3 | 2: Redis, replicas; vMCP doesn't re-init a 404ing backend | 1 | 3 | 3 | 2 | **83** | toolport |
| **Keep toolport + ToolHive, with the fixes** | 3: best (search, call, run_script, fetch_result) | 2: manual token re-mint | 3 | 3 | 1: one pod, process-local sessions | 1 | 2 | 1: one maintainer | 3: nothing to do | **73** | — |
| **agentgateway** + ToolHive `MCPServer` as the stdio runtime | 1: none; relies on the client | 3: Gateway API + CRDs, no DB | 3: named `authentik` provider, AS facade (live test UNCONFIRMED) | 2: HTTP via CRDs; stdio only standalone | 3: encrypted stateless session IDs, any replica; passes 404 to the client | 2 | 3 | 3 | 1 | **78** | toolport + vMCP + remote proxy + auth server |
| Envoy AI Gateway | 1 | 3 (needs Envoy Gateway) | 2: resource server only, no DCR facade | 1: no stdio | 3: encrypted multi-backend session IDs | 2 | 3 | 3 | 1 | **70** | toolport + vMCP |
| LiteLLM MCP gateway | 3: `search_tools`/`get_tool_schema`/`call_tool` | 2: `config.yaml`, Postgres | 1: JWT/OAuth2 inbound is paid; free SSO caps at 5 users | 2 | 2 | 1 | 2 | 2 | 1 | **62** | toolport |
| Archestra | 3: `search_tools`/`run_tool` on by default | 1: UI-first, Postgres, Terraform provider | 1: external-IdP JWT and SSO are Enterprise (free ≤30 users, commercial licence) | 3: one pod per server | 2 (404 re-init UNCONFIRMED) | 1 | 3 | 2: AGPL + Enterprise, releases several times a day | 0 | **58** | both |
| IBM ContextForge | 1: virtual servers; tool search is roadmap, code mode NOT_PLANNED | 1: config lives in Postgres (UI/API) | 2: generic OIDC SSO; RFC 9728, no DCR facade | 2: stdio only via a `translate` sidecar | 2: Redis, HPA | 1 | 3 | 3: IBM, no paid tier | 1 | **57** | toolport |
| Obot | 3: per-vMCP `search_tools`/`call_tool`, git-declarable | 2: Helm + git catalogs; Postgres; auth configured in the UI | **0: no generic OIDC provider, so no authentik** | 3: one Deployment per server | 1: in-flight requests not replayed | 1 | 3 | 2 | 0 | **53** | both |
| MCPJungle | 1: tool groups | 1: CLI registration; GitOps is roadmap | 0: static tokens only | 2 | 2: stateless per-call by default | 1 | 2 | 1 | 1 | **38** | toolport |
| **1mcp** | 2: opt-in `tool_list`/`tool_schema`/`tool_invoke`, regex/tag only, no code mode | 1: no Helm/CRDs, file state | 0: its own AS, each client approved in its admin UI, no IdP federation | 2: auto-restart covers stdio only | 0: no shared store, single replica | 1 | 1: no metrics; telemetry on by default | 1: one maintainer | 1 | **32** | toolport (worse) |

**Reading the table:**
- **The top three are close.** The difference between them is in R1 and R9.
- **ToolHive alone wins mostly because the migration is small** and nothing new is added.
- **agentgateway is the best gateway on paper.** It fixes F3, F4 and F5 by design, but needs more
  migration and gives up server-side discovery.

### 4b. Dropped, and why

| Candidate | Why it is out (checked 2026-12-17) |
|---|---|
| Docker MCP Gateway | Repo **archived** (`gh`: `archived: true`). It needs a Docker daemon, and inbound auth is one static bearer. |
| MetaMCP | Repo **archived**; last release 2025-12-19. It needed Postgres and was configured through its UI. |
| kmcp (kagent) | kagent removed the KMCP integration on 2026-10-15 (PR #3223); one commit in 90 days. Its pattern of running stdio pods with agentgateway as the adapter is worth remembering. |
| Microsoft mcp-gateway | Entra ID only. Servers are added through its REST API, not GitOps. Accepts only clients on MCP revision **2026-07-28**. One active committer. |
| Kong AI Gateway | `ai-mcp-proxy` and `ai-mcp-oauth2` are **Enterprise-only**. No search, no stdio, and sessions are not shared across instances. |
| Traefik Hub MCP Gateway | Paid Hub feature. Middleware per route (resource server, tool filter); no aggregation. Exact tier UNCONFIRMED. |
| Pomerium | Good MCP OAuth server in the open-source core (DCR, CIMD, resource metadata), but per route only: no aggregation, search or stdio. Usable as an auth edge only. |
| Unla | No tool search; config in a DB and UI; last release 2026-08-04. |
| Higress | Tool search needs Milvus plus an embedding API; configured through its console or Nacos; 1,546 open issues. |
| Lunar MCPX | Acquired by Boomi (closed 2026-07); open-source changelog stops at 2025-11. |
| TBXark/mcp-proxy | Serves each backend on its own path (no merged endpoint), static tokens, one maintainer. At most a stdio host. |
| sparfenyuk/mcp-proxy | A stdio-to-HTTP bridge only, and "not MCP OAuth compliant". Could replace ToolHive's bridge but nothing else. |
| mcpo | Converts MCP to **OpenAPI**. Claude Code speaks MCP. |
| mcp-router, lasso mcp-gateway, mcp-hub, Portkey, APISIX mcp-bridge, Smithery | Archived; stale since 2026-01; loopback-only; MCP code not in the open-source repo; one stdio server only; or hosted SaaS, respectively. |
| StacklokLabs/mcp-optimizer | Archived; merged into vMCP (counted under ToolHive alone). |

## 5. Notes on the top candidates

### 5.1 ToolHive alone

- **Discovery.**
  - The vMCP optimizer replaces the tool list with `find_tool`/`call_tool`, backed by SQLite FTS5
    plus embeddings. In Kubernetes it needs an `EmbeddingServer` (TEI) even for keyword-only
    search (<https://docs.stacklok.com/toolhive/guides-vmcp/optimizer>).
  - `spec.config.codeMode` adds a Starlark `execute_tool_script`.
- **Open upstream issues that matter, all checked 2026-12-17:**
  - [#6089](https://github.com/stacklok/toolhive/issues/6089): clients on the 2026-07-28 revision
    get the full tool list and `find_tool` fails. Which revision Claude Code negotiates is
    UNCONFIRMED.
  - [#7590](https://github.com/stacklok/toolhive/issues/7590): the optimizer can't be combined
    with Cedar authorization. That forces one vMCP per profile, which is the shape we already have.
  - [#7181](https://github.com/stacklok/toolhive/issues/7181): FTS5 disk I/O error under the
    operator's security hardening.
  - [#7069](https://github.com/stacklok/toolhive/issues/7069): vMCP opens a fresh backend client
    per call, so stateful backends lose state between calls.
- **Sessions.**
  - Redis gives multi-replica vMCP, and sessions are restored after a restart.
  - **vMCP does not re-initialize a backend that starts answering 404.** Calls in that client
    session keep failing until the client opens a new session (`docs/session-storage.md` in the
    toolhive repo).
  - The per-server proxy runner *does* re-initialize and replay against its own backend
    (`reinitializeAndReplay`). So F3 mostly goes away if every proxy keeps its sessions in Valkey,
    and an idle-TTL expiry is what is left.
- **F4 in source.**
  - `podBackendURL` (`pkg/transport/proxy/transparent/transparent_proxy.go`, about L931) rewrites
    a plain-http target to the pod IP. Then `req.Host = req.URL.Host` (about L647) sends that IP
    as `Host`.
  - No upstream issue exists yet. An https target avoids it, and an upstream fix looks small.
- **F2 in source.**
  - The operator compares container env with `reflect.DeepEqual`, so Reloader's default env
    strategy gets reverted.
  - It compares pod-template annotations only as a subset, so `reloader.stakater.com/rollout-strategy`
    set to annotations should survive. Not tested live.
- **Health.**
  - Apache-2.0. v0.80.0 shipped 2026-12-14, with 42 releases in 90 days and about 10 active
    committers.
  - Stacklok Enterprise gates the console, centralized audit and policy packs. vMCP, the optimizer
    and the auth server are not gated (<https://docs.stacklok.com/toolhive/enterprise>).

### 5.2 toolport (the baseline)

- **Discovery.** The best discovery surface of anything reviewed: search, call, `run_script` and
  `fetch_result`.
- **Health.**
  - MIT. v2.4.8 shipped 2026-12-11, with 32 releases in 90 days.
  - In the last 30 days btsouth wrote 118 of 122 commits.
  - Desktop-first (Tauri). Session state is process-local, and replicas are not a goal.
- **F3 does not match the code.** Since at least v2.3.0, `downstream.rs`
  `http_status_failure` handles a 400 or 404 on a legacy session:
  - it sets `session_invalid` and closes the connection, so the next call reconnects. It does not
    replay the call that failed;
  - the `session_invalid` code is present in the v2.3.0, v2.4.0 and v2.4.8 tags (checked via
    `gh api …/contents?ref=`);
  - it is skipped for `is_modern()` (2026-07-28) connections.

  So the reason for the watchdog in `docs/kubernetes/agentboard-mcp.md` ("never re-initializes")
  is stale or is about a different path, such as backoff, the modern protocol or startup. It
  needs a repro before an upstream issue is filed.

### 5.3 agentgateway (Linux Foundation; Solo.io is the main contributor)

- **Kubernetes.** Gateway API, the `AgentgatewayBackend`/`AgentgatewayPolicy` CRDs and Helm
  charts. No database.
  - Since kgateway 2.3.0 the agentgateway control plane lives in the agentgateway repo, and
    kgateway is Envoy-only.
- **Auth.**
  - `mcpAuthentication.provider` has a named **authentik** adapter
    (`controller/pkg/agentgateway/plugins/backend_policies.go`;
    `examples/mcp-authentication/README.md`).
  - The gateway serves protected-resource and AS metadata itself and adapts the IdP's metadata,
    so authentik's lack of DCR is covered with a pre-set `clientId`/`clientSecretRef`.
  - authentik tokens are validated directly. There are no per-profile embedded auth servers and no
    Valkey for auth.
- **Sessions.**
  - The session ID is an encrypted blob of the upstream session state. Any replica can resume it,
    including after a restart.
  - A backend that loses its session gets its 404 **passed through to the client**, which then
    initializes again, instead of the gateway wedging.
  - `failureMode: FailOpen` keeps serving from healthy targets.
- **Tool scoping and backend auth.**
  - `mcpAuthorization` (CEL) filters `tools/list` and denies calls. Targets can be chosen by JWT
    claims.
  - Backend auth from a secretRef, passthrough, OAuth token exchange or client credentials.
  - OTel metrics, logs and traces.
- **Gaps.**
  - No server-side lazy discovery. An AWS blog says Solo Enterprise has `get_tool`/`invoke_tool`;
    UNCONFIRMED.
  - stdio only in standalone config, not through the CRDs. So ToolHive `MCPServer`s stay as the
    stdio runtime, or kmcp-style pods use agentgateway as the adapter.
- **Health.** Apache-2.0, 6.9k★. v1.8.1 shipped 2026-12-01, with roughly monthly minor releases.

## 6. Shortlist

### A. ToolHive alone: vMCP per profile, toolport removed (recommended)

- **Replaces:** toolport, its watchdog, the client-token Secret and the seven anonymous remote
  proxies.
- **Keeps:** the ToolHive operator, `MCPServer`/`MCPRemoteProxy` backends, Valkey, the
  per-profile OAuth doors.
- **Fixes:** F1 (no per-profile bearer exists any more), F3 at the gateway, F5 (vMCP can run 2
  replicas on Redis) and F6 (3 hops become 2; 5 CRs become 3: `MCPGroup`, `VirtualMCPServer`,
  `MCPOIDCConfig`, plus the route).
- **Leaves:** F2 (switch Reloader to the annotations strategy) and F4 (https target or upstream
  fix).
- **Migration shape:**
  1. Set each backend's `groupRef` to its profile's group instead of `agent-tools`. Each backend
     is in exactly one profile today, and a groupRef takes one group.
     **Seven backends have no ToolHive object**, because toolport calls them itself with a
     `TOOLPORT_SECRET_<KEY>` bearer:

     | Backend | Profile | Bearer |
     |---|---|---|
     | `cloudflare` | networking | yes |
     | `home-assistant` | home | yes |
     | `arr-plex` | media | yes |
     | `arr-jellyfin` | media | yes |
     | `crosswatch` | media | yes |
     | `ecm` | media | yes |
     | `microsoft-docs` | research | none |

     Each becomes an **`MCPServerEntry`**, a remote backend that the vMCP calls directly with no
     proxy pod (toolhive `docs/operator/virtualmcpserver-api.md`,
     `cmd/thv-operator/api/v1beta1/mcpserverentry_types.go`). The entry has these fields:
     - `remoteUrl`;
     - `groupRef`, set to the profile's group;
     - `headerForward.addHeadersFromSecret`, which carries the bearer as `Bearer <token>` (same
       type as `MCPRemoteProxy`);
     - `allowPrivateEndpoint`, for the in-cluster `equestria` URLs.

     The bearers move out of the `toolport-backends` ExternalSecret into a Secret those entries
     read. No transparent proxy sits in the path, so F4 does not apply to them. This adds about
     half a day.

     **Done on 2026-12-17, ahead of the rest:** `toolport-mcp/server-entries.yaml`. They use
     `MCPExternalAuthConfig` `headerInjection`, not `headerForward`, because the vMCP's
     header-forward refuses `Authorization`. Until toolport is retired, only the OAuth doors have
     these seven backends. The media door switched to `conflictResolution: prefix` because
     arr-plex and arr-jellyfin share tool names.
  2. Add an `MCPToolConfig` where toolport filtered tools.
  3. Give each backend a `toolPrefix` so tool names stay distinct.
  4. Do the in-cluster door one of two ways:
     - an unauthenticated second vMCP per profile, guarded by a NetworkPolicy as today;
     - or one `incomingAuth: anonymous` vMCP per profile that is reachable only in-cluster.
     That is a design decision: see Q4.
  5. Run one profile (`research` is read-only and has 4 backends) side by side under a new
     hostname. Compare it with toolport for a week, then move the rest and delete `toolport/`,
     `toolport-mcp/` and the watchdog.
  6. Rewrite the skill and `docs/kubernetes/agentboard-mcp.md`.
- **Effort:** about 2–3 days (my estimate).
- **What is lost:**
  - toolport's `fetch_result` and `run_script` (vMCP's Starlark code mode is the nearest
    replacement);
  - one `toolport_search_tools` per profile; Claude Code's own `ToolSearch` replaces it.

### B. agentgateway in front of ToolHive `MCPServer`s

- **Replaces:** toolport, the seven vMCPs and their embedded auth servers, the `MCPRemoteProxy`
  doors, the `MCPOIDCConfig`s, and Valkey's auth role.
- **Keeps:** the ToolHive operator only as the stdio runtime, `MCPServer` pods without groups.
  Remote backends such as Cloudflare, homelable and browser go straight from agentgateway, which
  removes F4.
- **Fixes:** F1, F3 (404 passed to the client), F4, F5 (stateless, replicas) and F6 (one hop, and
  per profile one `HTTPRoute`, one `AgentgatewayBackend` and one policy).
- **Migration shape:**
  1. Install the agentgateway control plane and CRDs; one Gateway in `agents`.
  2. Per profile, an `AgentgatewayBackend` whose targets select the profile's ToolHive proxy
     Services (by label or static host).
  3. An `AgentgatewayPolicy` with `mcpAuthentication` (provider authentik, a pre-registered
     client) and a CEL tool allow-list.
  4. A second, auth-free listener for in-cluster callers, behind a NetworkPolicy.
  5. The same side-by-side trial on one profile.
- **Effort:** about 4–6 days (my estimate), plus learning a new control plane.
- **What is lost:** the same as A. The fallback for non-Claude-Code clients would be to keep
  toolport as one more backend behind it.

### C. Keep toolport + ToolHive, with the fixes

- **Effort:** whatever the other session lands.
- **Right choice if:** server-side discovery (`run_script`, `fetch_result`) is worth more than
  the risk of one maintainer and one pod.
- **To do:**
  - re-test F3 with a repro and file it upstream (§5.2);
  - move Reloader to the annotations strategy;
  - make token minting generate per-key so a new profile doesn't need a manual delete.

## 7. Open questions for you

1. **Is Claude Code the only client that matters?** If Codex or OpenCode sessions under Paseo use
   these servers too, their tool deferral decides whether server-side discovery (toolport, the
   vMCP optimizer, LiteLLM) is still needed.
2. **How much do you use `run_script` and `fetch_result`?** They are what option A or B would
   really lose. toolport's audit log or metrics could answer this.
3. **Which MCP revision does Claude Code negotiate today?** It decides whether #6089 blocks the
   vMCP optimizer, and how 2026-07-28-only gateways behave.
4. ~~**What should the in-cluster door look like** without toolport's bearer?~~ Settled
   2026-12-17: an anonymous vMCP per profile (`toolport-<p>-internal`) on the same MCPGroup,
   behind a NetworkPolicy admitting paseo and ws-david (today's trust model).
5. **Does Claude Code re-initialize cleanly on a 404 from the gateway?** agentgateway's recovery
   depends on it. Test it in the trial.
6. **Is a second control plane (agentgateway) acceptable,** next to Traefik and ToolHive?
7. **Should the stale F3 diagnosis be corrected** in `docs/kubernetes/agentboard-mcp.md` once it is
   reproduced, or left until the fixes session concludes?

## 8. Sources

All checked 2026-12-17. Repo facts (latest release, stars, archived, licence) come from
`gh api repos/<owner>/<repo>` and `gh release list`. Source claims come from shallow clones of
each default branch.

- **Claude Code tool search:** <https://code.claude.com/docs/en/mcp#scale-with-mcp-tool-search>
- **ToolHive:**
  - <https://github.com/stacklok/toolhive> (v0.80.0, 2026-12-14)
  - `docs/session-storage.md`
  - `pkg/transport/proxy/transparent/transparent_proxy.go`
  - `cmd/thv-operator/controllers/mcpremoteproxy_controller.go`
  - <https://docs.stacklok.com/toolhive/guides-vmcp/optimizer>
  - <https://docs.stacklok.com/toolhive/guides-vmcp/scaling-and-performance>
  - <https://docs.stacklok.com/toolhive/enterprise>
  - issues #6089, #7069, #7181, #7218, #7590
- **toolport:** <https://github.com/btsouth/toolport> (v2.4.8, 2026-12-11), `src-tauri/src/downstream.rs`, `docs/headless.md`
- **agentgateway:**
  - <https://github.com/agentgateway/agentgateway> (v1.8.1, 2026-12-01)
  - `crates/agentgateway/src/mcp/handler.rs`
  - `examples/mcp-authentication/README.md`
  - <https://agentgateway.dev/docs/kubernetes/latest/documentation/mcp/auth/setup/>
  - <https://github.com/kgateway-dev/kgateway>
- **Envoy AI Gateway:** <https://github.com/envoyproxy/ai-gateway> (v1.3.0, 2026-11-18), `api/v1alpha1/mcp_route.go`, `internal/mcpproxy/crypto.go`
- **1mcp:**
  - <https://github.com/1mcp-app/agent> (v0.41.0, 2026-12-16)
  - `docs/site/en/guide/essentials/configuration.md` (lazy loading)
  - `docs/site/en/guide/advanced/authentication.md`
  - `docs/site/en/guide/advanced/enterprise.md`
  - `docs/site/en/guide/advanced/observability.md`
- **IBM ContextForge:** <https://github.com/IBM/mcp-context-forge> (v1.1.3, 2026-12-09), `docs/docs/manage/scale.md`, `docs/docs/architecture/rfc9728-compliance.md`, epics #2952, #2110
- **LiteLLM:**
  - <https://docs.litellm.ai/docs/mcp>
  - <https://docs.litellm.ai/docs/mcp_oauth>
  - `litellm/proxy/_experimental/mcp_server/tool_search.py`
  - `litellm/repositories/user_repository.py`
- **Obot:** <https://github.com/obot-platform/obot> (v0.29.1, 2026-12-08), `docs/docs/configuration/auth-providers.md`, `docs/docs/mcp-gateway/server-types.md`, `docs/docs/operations/high-availability.md`
- **Archestra:** <https://github.com/archestra-ai/archestra>, <https://archestra.ai/docs/platform-mcp-gateway>, <https://archestra.ai/docs/get-started/pricing>
- **MCPJungle:** <https://github.com/mcpjungle/MCPJungle> (0.4.7), `docs/limitations.mdx`, `docs/roadmap.mdx`
- **Microsoft mcp-gateway:** <https://github.com/microsoft/mcp-gateway>, `docs/mcp-2026-07-28.md`
- **kmcp:** <https://github.com/kagent-dev/kmcp>; kagent PR <https://github.com/kagent-dev/kagent/pull/3223>
- **Docker MCP Gateway:** <https://github.com/docker/mcp-gateway> (archived)
- **MetaMCP:** <https://github.com/metatool-ai/metamcp> (archived)
- **Kong:** <https://developer.konghq.com/plugins/ai-mcp-proxy/>, <https://developer.konghq.com/plugins/ai-mcp-oauth2/>
- **Traefik Hub:** <https://doc.traefik.io/traefik-hub/mcp-gateway/mcp>
- **Pomerium:** <https://www.pomerium.com/docs/capabilities/mcp>
- **Others:**
  - <https://github.com/AmoyLab/Unla>
  - <https://github.com/higress-group/higress>
  - <https://www.techzine.eu/news/devops/143228/boomi-completes-acquisition-of-ai-gateway-lunar-dev/>
  - <https://github.com/TBXark/mcp-proxy>
  - <https://github.com/sparfenyuk/mcp-proxy>
  - <https://github.com/open-webui/mcpo>
