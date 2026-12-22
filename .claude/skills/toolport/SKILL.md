---
name: toolport
description: Use when you need homelab tools through the toolport-* MCP servers -- toolport-infrastructure, toolport-networking, toolport-home, toolport-media, toolport-postgres, toolport-research, toolport-browser or toolport-finance (Kubernetes, Docker, UniFi, Tailscale, NetBird, homelable, Technitium, the network map's Neo4j, Cloudflare, GitHub, Forgejo, Pulumi, OpenBao, Home Assistant, the *arr stack, ECM, Teamarr, every Postgres database, docs search, the logged-in agent browser, Sure personal finance). Which server holds which tools, how tools are named, and how to script many calls at once; read it before concluding a capability is unavailable.
---

# The toolport-* MCP servers

Eight MCP servers, one per profile. Each is a ToolHive VirtualMCPServer that
lists its backends' tools **directly**: find one with your client's own tool
search (`ToolSearch` in Claude Code) and call it by name.

The gateway called toolport is gone (2026-12-22); only the server names
survive. There is no `toolport_search_tools`, `toolport_call_tool`,
`toolport_run_script`, `toolport_fetch_result` or `toolport_status`, and no
`<server>__<tool>` names. A note or runbook that uses them predates this:
translate with the naming rule below.

## Which server, and what the tools are called

| Server | Backends | Tool names |
| --- | --- | --- |
| `toolport-infrastructure` | `kubernetes`, `docker-{celestia,luna,skystar,alpha-site}`, `github`, `forgejo`, `pulumi`, `openbao` | `toolhive-<backend>_<tool>` |
| `toolport-networking` | `unifi-{network,protect,access}`, `tailscale`, `netbird`, `homelable`, `technitium`, `neo4j` | `toolhive-<backend>_<tool>` |
| | `cloudflare`, `homelab-diagram` | `<backend>_<tool>` |
| `toolport-media` | `teamarr`, `tdarr`, `maintainerr`, `jellyfin`, `plex`, `silo` | `toolhive-<backend>_<tool>` |
| | `arr-plex`, `arr-jellyfin`, `ecm`, `crosswatch` | `<backend>_<tool>` |
| `toolport-research` | `context7`, `nuget`, `degoog` | `toolhive-<backend>_<tool>` |
| | `microsoft-docs` | `microsoft-docs_<tool>` |
| `toolport-home` | `ha-mcp` (admin), `home-assistant` (Assist) | the tool's own: `ha_*`, `<domain>__Hass*` |
| `toolport-postgres` | every database in the estate | the tool's own: `execute_sql_<db>`, `search_objects_<db>` |
| `toolport-browser` | the shared, human-logged-in Chromium | the tool's own: `browser_*` |
| `toolport-finance` | `sure` | the tool's own: `get_accounts`, ... |

So `kubernetes__list_resources` is now `toolhive-kubernetes_list_resources` on
`toolport-infrastructure`. The backend's part keeps the server's own spelling,
hyphens included (`toolhive-context7_resolve-library-id`).

A capability missing from one server is usually just on another. If a whole
backend's tools are missing from its server, the backend is unhealthy: vMCP
drops an unhealthy backend's tools and adds them back when it recovers.

## Many calls at once: `execute_tool_script`

Every server has `execute_tool_script`, which runs a **Starlark** (Python-like,
not JavaScript) script server-side. Use it to loop, fan out, or cut a large
result down before it reaches your context. Only what you `return` comes back.

```python
pods = call_tool("toolhive-kubernetes_list_resources",
    resource_type="namespaced", version="v1", resource="pods", namespace="agents")
names = ["celestia", "luna"]
ps = parallel([lambda n=n: call_tool("toolhive-docker-%s_list_containers" % n) for n in names])
return {"pods": str(pods)[:2000], "containers": [str(p)[:500] for p in ps]}
```

- `call_tool("<name>", arg=value, ...)` works for every tool; names with a
  hyphen cannot be called as plain functions. Tools are this server's only.
- `parallel([...])` runs up to 10 at a time. Bind the loop variable
  (`lambda n=n:`) or every call sees the last value.
- Pass inputs in `data` and read them as the global `data`.
- Limits: 5 minutes per inner call, 100,000 steps, 128 MiB, two scripts at a
  time per server. No imports, no files, no network except through tools.
- A failed script does not undo calls that already ran.

## Rules

- **There is no human approval step.** Destructive calls go straight through:
  be as careful as you would calling the backend directly.
- **Postgres** is read-write as the cluster superuser, so be deliberate with
  anything but SELECT; `authentik` (the SSO database) is read-only. A `-` in a
  database name is written `_` (`execute_sql_jellyfin_pg`).
- **Read-only backends**: `netbird` (change NetBird in stacks/netbird),
  `technitium`, `neo4j` (saved queries in docs/network-map/queries.md),
  `cloudflare`, `crosswatch`.
- **tdarr** has nothing that deletes media or touches users or plugin code.
  **maintainerr**: load the `maintainerr` skill first; the tools that change
  what gets deleted are hidden.
- **homelab-diagram** edits the diagram open in a human's editor tab. With no
  tab open every tool says so; ask them to open it.
- **finance** is household financial data: read what the task needs.
- **The agent browser**: load the `agent-browser` skill before the first call.
  It holds the rules (read only, never type a credential, the deny list, your
  own tab) and where its files land.
- **An app that is shed 01:00-07:00 Eastern** (`ecm`, `arr-*`) fails in that
  window; that is not a fault.

## Where it is configured

In git, `kubernetes/apps/agents`: the doors in `toolport-mcp/` (its
`kustomization.yaml` explains the shape), most backends in
`agent-tools-servers/`, remote ones in `toolport-mcp/server-entries.yaml`.
A backend joins a door through its `groupRef`.

Every door has its own URL and no client holds a token. The entries in
`.mcp.json` read `TOOLPORT_<PROFILE>_URL`:

- Off-cluster, `.config/mise.toml` sets each one to
  `https://toolport-<profile>.agents.<root domain>/mcp`, an OAuth door (LAN or
  Tailscale). Start the client from a shell where mise is active in the repo.
- In paseo and kube-coder workspaces the pod's own variable points at the
  in-cluster door, which needs no login. A `Needs authentication` there means
  the variable is missing, not a login to do.

Troubleshooting: `docs/kubernetes/agentboard-mcp.md`.
