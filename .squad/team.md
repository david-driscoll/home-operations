# Squad Team

> home-operations: one repository for a homelab of Docker hosts, a Kubernetes cluster and many self-hosted apps

## Coordinator

| Name | Role | Notes |
|------|------|-------|
| Squad | Coordinator | Routes work, enforces handoffs and reviewer gates. |

## Members

| Name | Role | Charter | Status |
|------|------|---------|--------|
| Morpheus | Lead / Architect | `.squad/agents/morpheus/charter.md` | ✅ Active |
| Trinity | Pulumi & Docker Hosts Engineer | `.squad/agents/trinity/charter.md` | ✅ Active |
| Tank | Kubernetes Platform & Flux Engineer | `.squad/agents/tank/charter.md` | ✅ Active |
| Seraph | Self-Hosted Apps Engineer | `.squad/agents/seraph/charter.md` | ✅ Active |
| Oracle | Storage & Observability Engineer | `.squad/agents/oracle/charter.md` | ✅ Active |
| Niobe | Network & Identity Engineer | `.squad/agents/niobe/charter.md` | ✅ Active |
| Neo | Reviewer | `.squad/agents/neo/charter.md` | ✅ Active |

## Built-in Support Agents

| Name | Role | Charter | Status |
|------|------|---------|--------|
| Scribe | Decision Merger | `.squad/agents/scribe/charter.md` | 📋 Silent |
| Ralph | Work Monitor | `.squad/agents/ralph/charter.md` | 🔄 Monitor |
| Rai | RAI Reviewer | `.squad/agents/rai/charter.md` | 🛡️ RAI |
| Fact Checker | Devil's Advocate & Verification Agent | `.squad/agents/fact-checker/charter.md` | 🔍 Verifier |

## Project Context

- **Project:** home-operations
- **Owner:** David Driscoll
- **Created:** 2026-12-30
- **Description:** Pulumi manages the Docker hosts and outside services, Flux deploys the Kubernetes cluster, and both run many self-hosted apps.
- **Stack:** Pulumi TypeScript (run by Node, no build step), Flux CD on Talos, Docker Compose under Dockge, mise, hk
- **Clusters:** Equestria (Kubernetes); Celestia, Luna, Skystar and Alpha Site (Docker)
- **Issues:** `home-operations/squad`, private, on the estate's Forgejo. While Ralph's CronJob is in dry run, take work only from David directly.
- **Pull requests:** GitHub, `david-driscoll/home-operations`. A merge deploys.
