# Work Routing

How to decide who handles what.

## Routing Table

| Work Type | Route To | Examples |
|-----------|----------|----------|
| Architecture, research, planning, triage | Morpheus | A rough idea, a change that spans trees, an issue nobody has sorted |
| Pulumi, Docker hosts, CI and tooling | Trinity | `stacks/`, `components/`, `sdks/`, `dynamic/`, `docker/`, `.github/`, `.config/`, Renovate, apm, `pulumi`, `github-actions` |
| Flux, Talos and the cluster platform | Tank | `flux-system`, `talos/`, `clusters/`, `system-upgrade`, `kube-system` add-ons, `falco-system`, `trivy-system` |
| Self-hosted apps and images | Seraph | `kubernetes/apps/equestria/`, `stargate-command`, `coder`, `agents`, `images/`, `dashboard/`, media and IPTV |
| Storage, databases, backups, monitoring | Oracle | Longhorn, VolSync, CloudNativePG, Garage, `database`, `observability`, Gatus, alert triage, runbooks |
| Networks, DNS, ingress, logins, secrets | Niobe | UniFi, NetBird, Tailscale, Cilium policy, CoreDNS, `network`, `cert-manager`, Cloudflare, Authentik, OpenBao, `external-secrets`, SOPS, `bootstrap/` |
| Review and merge gate | Neo | Every Squad PR, risk classification, Pulumi previews, Flux renders, test evidence |

When a change crosses areas, the member who owns the cause leads and the others review their part.
Morpheus settles ties. An app's volume or database is Oracle's, its route or login is Niobe's, and
the app itself is Seraph's.

## Issue Routing

Issues live in `home-operations/squad`, a private repository on the estate's Forgejo, not on GitHub.
`stacks/system/forgejo-bots.ts` manages it, its labels and an account per member. Ralph's CronJob
(`kubernetes/apps/agents/squad-ralph`) hands them out; `docs/agents/squad.md` explains it. While its
`DRY_RUN` is `"true"` it only logs, and work comes only from David directly.

| Label | Meaning | Who |
|-------|---------|-----|
| `squad` | Needs triage: check it is clear, add acceptance criteria and a member label | Morpheus |
| `squad:{name}` | Belongs to that member. Does not start work by itself | Named member |
| `ready` | Released for building | Added by David only |
| `in-progress` | Being worked on | Ralph |
| `waiting` | Needs an answer from David | The member asking |

1. Morpheus triages every issue labelled `squad`, and never adds `ready`.
2. Work starts only when David's own account added `ready`. Ralph checks who added it, and takes it off again otherwise. Any member may file follow-up issues; none may release them.
3. At most two issues are built at once, each in its own git worktree and branch.
4. A member who needs David's yes writes the question on the issue, assigns David, labels it `waiting` and stops.
5. On the forge, act as yourself: `scripts/fj-as {name} issue ...` in the paseo pod. The forge's MCP tools and plain `fj`
   post as `claude-code`.

## Rules

1. **Eager by default** — spawn all agents who could usefully start work, including anticipatory downstream work.
2. **Scribe always runs** after substantial work, always as `mode: "background"`. Never blocks.
3. **Quick facts → coordinator answers directly.** Don't spawn an agent for "what port does the server run on?"
4. **When two agents could handle it**, pick the one whose domain is the primary concern.
5. **"Team, ..." → fan-out.** Spawn all relevant agents in parallel as `mode: "background"`.
6. **Anticipate downstream work.** While a change is being built, Neo can already list what must be true before it merges.
7. **Issue-labeled work** — when a `squad:{member}` label is applied to an issue, route to that member. Morpheus handles all `squad` (base label) triage.

## Work Type → Agent

| Work Type | Primary | Secondary |
|-----------|---------|----------|
| Lead / Architect | Morpheus | — |
| Pulumi & Docker Hosts Engineer | Trinity | — |
| Kubernetes Platform & Flux Engineer | Tank | — |
| Self-Hosted Apps Engineer | Seraph | — |
| Storage & Observability Engineer | Oracle | — |
| Network & Identity Engineer | Niobe | — |
| Code Reviewer | Neo | — |
