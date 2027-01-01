---
description: "Patterns and gotchas for Docker Compose services and DockgeLxc variable substitution in the homelab setup"
applyTo: "docker/**"
---

# Docker / Dockge Memory

Homelab Docker Compose patterns, DockgeLxc variable scoping, and Traefik routing conventions.

## DockgeLxc Variable Scoping: `${CLUSTER_DOMAIN}` vs `${searchDomain}`

Use `${CLUSTER_DOMAIN}` for service URLs when the hostname must be unique per-cluster (all three hosts share the same domain but different subdomains). Use `${searchDomain}` only for truly host-global domains that are the same across all clusters.

| Variable            | Scope         | Example value            |
| ------------------- | ------------- | ------------------------ |
| `${searchDomain}`   | Host / global | `<root domain>`          |
| `${CLUSTER_DOMAIN}` | Per cluster   | `celestia.<root domain>` |

Traefik router rule and `x-dockge.urls` should use `${APP}.${CLUSTER_DOMAIN}` so the URL is distinct per cluster:

```yaml
traefik.http.routers.myapp.rule: Host(`${APP}.${CLUSTER_DOMAIN}`)
x-dockge:
  urls:
    - https://${APP}.${CLUSTER_DOMAIN}
```

## Traefik DoH Routing

Route DNS over HTTPS (`/dns-query`) to the application's HTTP admin port (e.g., 5380), not port 443. Traefik handles TLS termination and proxies plain HTTP to the app.

```yaml
traefik.http.routers.myapp-doh.rule: Host(`${APP}.${CLUSTER_DOMAIN}`) && Path(`/dns-query`)
traefik.http.routers.myapp-doh.entrypoints: websecure
traefik.http.routers.myapp-doh.tls.certresolver: le
traefik.http.routers.myapp-doh.service: myapp-doh
traefik.http.services.myapp-doh.loadbalancer.server.port: 5380
```

## Host Networking (Luna) Pattern

Services on `luna` use `network_mode: host` — no Traefik labels. Access is direct by IP. DoH and admin endpoints go in `x-dockge.urls` as direct IP references:

```yaml
x-dockge:
  urls:
    - http://${ipAddress}:5380
    - https://${ipAddress}:53443
    - https://${ipAddress}:53443/dns-query
```

## Removing a Stack

Deleting `docker/<host>/<stack>/`, or adding an `.ignore` to it, removes the stack from the host on the next run of the site's Pulumi stack:

- **Containers and networks go.** Each host has a `<host>-prune-removed-stacks` Command (`components/dockgeStackPrune.ts`). It records the declared stacks in `/opt/stacks/.pulumi-managed-stacks-<dockge name>`, and removes by Compose's project label whatever an earlier apply recorded and this one no longer declares. The label is the stack's directory name, so never set a top-level `name:` in a `compose.yaml`.
- **Then the files.** Pulumi deletes the removed stack's resources afterwards, and the `rm -rf /opt/stacks/<stack>` on its `delete-<stack>-on-remove` Command is what removes the files. Deleting a file-copy resource leaves the file on the host.
- **Data stays.** Named volumes and the bind mounts under `/opt/stacks-data/<stack>/` are kept, so removing a stack's data is a separate decision.
- **Only on removal.** A stack that is still declared is never touched, whether its resources are updated, replaced or renamed.
- **The record must exist first.** A host's first apply with the prune only writes the record. A stack removed in that same apply is not stopped.
- **Not covered.** `pulumi destroy`, removing a whole host, or removing its last stack leaves containers running; the prune refuses an empty list.

The per-stack `teardown` Command is inert: it waits for `compose.yaml` to be gone, which never happens before it runs.

Until the prune existed, a removed stack's containers kept running, orphaned. To find any left behind, look for a Compose project with no matching active stack:

```bash
docker ps -a --format '{{.Label "com.docker.compose.project"}} {{.Names}} {{.Status}}'
```
