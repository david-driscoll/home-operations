# security-scan: the supply-chain gate

A Renovate update that brings in a **malicious package** or a **new, fixable
HIGH/CRITICAL vulnerability** does not merge. That includes the ones that
merge themselves ([renovate-automerge.md](./renovate-automerge.md)). The check
is `scripts/security-scan`. Two thin workflows run it, one per forge:

| Forge | Workflow | Status context to require |
| --- | --- | --- |
| Forgejo (`github-mirror/home-operations`) | `.forgejo/workflows/security-scan.yml` | `security-scan / Security Scan (pull_request)` |
| GitHub (`david-driscoll/home-operations`) | `.github/workflows/security-scan.yaml` | `Security Scan` |

The Forgejo copy is the one that matters. Renovate's branches and pull
requests exist only on the forge. Only `main` crosses to GitHub
([forgejo-github-mirror.md](./runbooks/forgejo-github-mirror.md)). Forgejo
reads `.forgejo/workflows/` and ignores `.github/workflows/` while that
directory exists, so there have to be two files. Keep them in step by hand,
like the flate and Image Check twins.

## What it checks

Everything is measured against the **merge base** with `main`. A branch that
is behind is read correctly, and a problem `main` already has does not fail
an unrelated bump.

| Step | Looks at | Fails on |
| --- | --- | --- |
| OSV-Scanner | every tracked lockfile (`package-lock.json` today), head vs base | any `MAL-` record in the head, even one `main` already has; a HIGH/CRITICAL advisory group (CVSS ≥ 7.0) the base did not have. Skipped when no lockfile changed, except the `MAL-` check |
| NuGetAudit | changed `.cs` file-based apps with `#:package` (the repo's only NuGet consumers), and changed `*.csproj`, `Directory.Packages.props` or `packages.lock.json` | `NU1903` high, `NU1904` critical, `NU1900` (audit data unreadable). `NU1901`/`NU1902` stay warnings |
| Trivy | every image reference the branch adds under `kubernetes/` or `docker/`: `image:` lines and `repository:` + `tag:`/`digest:` pairs | a fixable HIGH/CRITICAL that the image it replaces did not already have. A brand-new image fails on any fixable HIGH/CRITICAL |
| Kubescape | changed raw workload manifests | nothing. It is advisory (see below) |

Trivy runs `trivy image --image-src remote --platform linux/amd64 --scanners
vuln --severity HIGH,CRITICAL --ignore-unfixed --exit-code 1`. That needs no
Docker daemon. Each tag is first resolved to its linux/amd64 digest with
`crane`, and that digest is what gets scanned and reported. References that
still hold `${...}` and images on the forge's own registry are skipped.

Main's `package-lock.json` carried 28 HIGH/CRITICAL advisory groups when this
landed (axios 1.6.2, cross-spawn, shell-quote and others). Without the
base-vs-head comparison, every npm bump would fail.

### Known gaps

- **Flux-substituted images.** A version that lives in `versions.env` or a
  `ks.yaml` `postBuild` is a `${VAR}` in the manifest, and this step skips it.
  flate's rendered diff would see it. The scan runs on source.
- **HelmRelease workloads.** Kubescape sees raw manifests only, and those
  often fail to parse while they hold `${...}`.
- **Transitive npm and NuGet** dependencies are scanned through the lockfile
  for npm. File-based .NET apps have no lockfile, so NuGetAudit's
  `NuGetAuditMode=all` covers their transitive dependencies at restore time.
- **Unscored advisories.** An advisory group with no CVSS score never fails
  the gate. It is reported as a warning. `MAL-` records have no score either,
  so they are matched by id.

## Results

- A Markdown table per step goes to the job summary (`$GITHUB_STEP_SUMMARY`).
  Both forges read it; Forgejo needs Runner ≥ 13.2 and the estate runs 13.3.0.
- **PR comment.** When the job fails, the last step upserts one comment on the
  pull request, found again by `<!-- security-scan -->`. When a later push
  passes, it rewrites that comment to say so. A pass never creates one. The
  endpoint is `/repos/{owner}/{repo}/issues/{n}/comments` on both forges:
  - **Forgejo:** detected by `FORGEJO_ACTIONS=true`. It uses `MIRROR_FORGEJO_URL`
    with `/api/v1`, and `Authorization: token`.
  - **GitHub:** it uses `GITHUB_API_URL`, and `Authorization: Bearer`.
- **SARIF:** GitHub only, and only from pushes to `main`. A separate job holds
  `security-events: write` and uploads OSV's SARIF; the repository is public,
  so code scanning is free. The forge has no code-scanning UI.

## Accepting a risk

Every ignore must expire.

- **Lockfiles:** `osv-scanner.toml` at the repo root, `[[IgnoredVulns]]` with
  `id`, `effectiveUntil = 2027-01-31` (an unquoted date) and `reason`. The
  script refuses any `MAL-` id there.
- **Images:** `.trivyignore.yaml`, under `vulnerabilities:`, with `id`,
  `statement` and `expired_at`.
- **NuGet:** a `#:property NuGetAuditSuppress=...` line in the file, or bump
  the package.

The branch's own copy of each file applies. Renovate never edits them, and
the forge merges only Renovate's pull requests unattended, so a change to one
is a reviewed change.

## The scanners' own supply chain

Trivy's release channel was compromised in March 2026 (CVE-2026-33634 /
GHSA-69fq-xp46-6x23):

- the v0.69.4 binaries and images;
- Docker Hub `aquasec/trivy:0.69.5` and `0.69.6`;
- 76 of 77 `trivy-action` tags and every `setup-trivy` tag, force-pushed.

Therefore:

- **No scanner action.** There is no `aquasecurity/trivy-action`,
  `setup-trivy` or `osv-scanner-action`. The scanners are release binaries.
- **Checksums.** Every binary is pinned by SHA-256 in
  `scripts/security-scan.env`. A mismatch exits 3, and the job fails closed.
- **Cosign on every run.** Trivy is also verified on each run with cosign,
  against `https://github.com/aquasecurity/trivy/.github/workflows/reusable-release.yaml@refs/tags/v<version>`
  (exact identity, GitHub OIDC issuer). cosign itself is pinned by checksum
  only.
- **Pinned actions.** Every `uses:` is a full commit SHA. Bare refs work on
  the forge because the instance sets `DEFAULT_ACTIONS_URL=github`.
- **No tokens for the scanners.** They run with every token variable stripped
  from their environment, and checkout does not persist credentials. The token
  reaches only the comment step. On the forge, that token can push to a
  same-repository branch.
- **No automerge for the gate itself.** Renovate never automerges a scanner,
  or anything in the gate's three files ("Security scanners: never
  automerge"). `actions/checkout` is in those files, so its bumps now wait for
  a person everywhere.

### Bumping a scanner

Renovate raises the version and the checksum in `scripts/security-scan.env`
together. It copies the checksum from the release's own checksum file and does
not check who signed that file. A green PR therefore proves the download
matches the release, not that the release is genuine. Only Trivy's signature is
checked in CI, so verify the others before merging:

```bash
# cosign: check the checksum file with the cosign already pinned.
gh release download vX.Y.Z -R sigstore/cosign -p 'cosign_checksums.txt*'
cosign verify-blob cosign_checksums.txt --bundle cosign_checksums.txt.sigstore.json \
  --certificate-oidc-issuer https://accounts.google.com \
  --certificate-identity keyless@projectsigstore.iam.gserviceaccount.com
grep ' cosign-linux-amd64$' cosign_checksums.txt

# osv-scanner: check the binary against the release's build provenance.
gh release download vX.Y.Z -R google/osv-scanner -p osv-scanner_linux_amd64 -p multiple.intoto.jsonl
cosign verify-blob-attestation osv-scanner_linux_amd64 --bundle multiple.intoto.jsonl \
  --type slsaprovenance \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-identity-regexp '^https://github.com/slsa-framework/slsa-github-generator/\.github/workflows/generator_generic_slsa3\.yml@refs/tags/v[0-9.]+$' \
  --certificate-github-workflow-repository google/osv-scanner \
  --certificate-github-workflow-ref refs/tags/vX.Y.Z
sha256sum osv-scanner_linux_amd64

# Trivy: the same check on its checksum file.
gh release download vX.Y.Z -R aquasecurity/trivy -p 'trivy_X.Y.Z_checksums.txt*'
cosign verify-blob trivy_X.Y.Z_checksums.txt --bundle trivy_X.Y.Z_checksums.txt.sigstore.json \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-identity 'https://github.com/aquasecurity/trivy/.github/workflows/reusable-release.yaml@refs/tags/vX.Y.Z'
grep 'Linux-64bit.tar.gz$' trivy_X.Y.Z_checksums.txt
```

Before taking a release, read its advisories (`gh api
/repos/<owner>/<repo>/security-advisories`) and wait out the three days the
rest of the estate waits.

## Kubescape is advisory

Kubescape runs as its own job, `Kubescape (advisory)`. It is never required,
and it passes whatever it finds. On 2026-12-13, four of this repo's CronJobs
each tripped six HIGH controls, so gating on it today would block nearly every
manifest change. To make it gate, set the repository variable
`SECURITY_SCAN_KUBESCAPE_ENFORCE=true` on the forge, on GitHub, or both. Its
threshold is `KUBESCAPE_SEVERITY_THRESHOLD`, default `high`.
