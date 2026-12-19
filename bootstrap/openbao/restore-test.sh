#!/usr/bin/env bash
#
# restore-test.sh — one-time provisioning for the Phase 5 monthly restore
# test (RUNBOOK Scenario D): a `restore-test` policy that can read exactly one
# canary path, and an AppRole carrying it.
#
#   ./restore-test.sh status    report where things stand; changes nothing
#   ./restore-test.sh init      write policy + role, mint credentials
#
# Why this exists: the monthly job in equestria restores the nightly dump
# into a scratch server and must prove a KV read works. OpenBao ≥ 2.5.3
# disables unauthenticated generate-root, so "just make a root token against
# the restored copy" is not a plan — instead the job logs in with an AppRole
# minted here against the LIVE cluster. The credential rides along inside
# every dump, so it works against the restored copy by construction, and a
# successful login doubles as proof the auth backends survived the round trip.
#
# `init` is idempotent, and converges rather than only creating: the policy and
# the approle role are rewritten from this script every run (both are PUTs), so
# editing CANARY_PATH here and re-running is how a canary move actually lands.
# The credentials are the irreversible half and stay guarded -- an existing
# sealed approle file is left alone, never overwritten.
#
# Requires: bao, sops, jq, an age key, BAO_ADDR at the equestria cluster
# (https://bao.equestria.<root domain>), and BAO_TOKEN holding a token with
# the `admin` policy — policy and approle writes are beyond the pulumi role.
# If no admin token exists, regenerating one from the recovery shares needs
# the listener's `disable_unauthed_generate_root_endpoints` flipped first
# (see docs/openbao-migration/STATUS.md, "facts established the hard way").
#
# After `init`, copy the two values into the equestria repo secret the job
# reads — the script prints the exact commands. Two encrypted copies, two
# repos, ONE minting event: if the role is ever re-minted, update both.
set -Eeuo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly HERE
REPO_ROOT="$(git -C "${HERE}" rev-parse --show-toplevel)"
readonly REPO_ROOT
readonly APPROLE_FILE="bootstrap/openbao/restore-test-approle.sops.yaml"

# The canary is the same key PLAN §Verification and RUNBOOK Scenario B read.
# If it ever moves, change it here, in the openbao-replica helmrelease
# (CANARY_PATH), in docker/alpha-site/bao-standby/restore.sh, and in the
# RUNBOOK together -- scripts/bao-reorg/plan.ts calls those out by name.
#
# Moved from secrets/data/shared/cloudflare-<root-domain-slug> by the reorganisation
# (docs/openbao-shared-secrets-reorg.md). The other three were updated when that
# landed; this one could not be, because it was still in the vault repo. The
# `restore-test` POLICY IN THE LIVE SERVER STILL GRANTS THE OLD PATH, and
# phase 5 has now reaped `shared/` -- so the role can currently read NOTHING
# (404 on the destroyed old path, 403 on the new one) and the monthly test will
# fail at the canary read. Re-run `./restore-test.sh init` with an admin token
# to converge the policy; `status` reports the drift without one.
#
# THE DRIFT IS NOW WATCHED DAILY rather than discovered monthly, by the
# `canary-check` CronJob in
# kubernetes/apps/kube-system/openbao-replica/resources/canary-check.sh. It logs
# in as the role and reads CANARY_PATH against the live server, so it needs no
# admin token and can run unattended -- which `status` cannot, because reading
# the policy DOCUMENT is itself an admin operation (the `else` branch below
# cannot tell "policy missing" from "this token may not read it"). A 403 there
# is this exact drift and the job says so; `init` here is still the fix.
# Moved again on 2026-09-29, from the domain-named cloudflare path to the
# neutral one below (docs/plans/private-domain-scrub.md, phase 3b).
readonly CANARY_PATH="secrets/data/third-party-tokens/cloudflare/dns-zone"

log()  { printf '  %s\n' "$*"; }
ok()   { printf '  ✓ %s\n' "$*"; }
warn() { printf '  ! %s\n' "$*" >&2; }
die()  { printf '\nERROR: %s\n' "$*" >&2; exit 1; }

preflight() {
  local missing=()
  for c in bao sops jq; do command -v "$c" >/dev/null || missing+=("$c"); done
  [[ ${#missing[@]} -eq 0 ]] || die "missing command(s): ${missing[*]}"
  [[ -n "${BAO_ADDR:-}" ]] || die "BAO_ADDR is not set — use https://bao.equestria.<root domain>"
  # Any source sops itself accepts: since the post-quantum move the key is a
  # 1Password item handed over by SOPS_AGE_KEY_CMD, and a laptop has no file.
  [[ -n "${SOPS_AGE_KEY:-}" || -n "${SOPS_AGE_KEY_CMD:-}" || ( -n "${SOPS_AGE_KEY_FILE:-}" && -f "${SOPS_AGE_KEY_FILE}" ) ]] \
    || die "no age key: set SOPS_AGE_KEY_CMD, SOPS_AGE_KEY, or SOPS_AGE_KEY_FILE to an existing file — required to write ${APPROLE_FILE}"
  # sops resolves .sops.yaml from the CURRENT DIRECTORY (see equestria-init.sh
  # for the scar tissue behind this), and prove the encrypt path before
  # minting anything.
  cd "${REPO_ROOT}"
  printf 'canary: ok\n' \
    | sops --encrypt --filename-override "bootstrap/openbao/preflight-canary.sops.yaml" /dev/stdin >/dev/null \
    || die "sops cannot encrypt (checked before touching the server) — fix this first"
}

seal_to() {
  local rel="$1" abs="${REPO_ROOT}/$1"
  [[ -e "${abs}" ]] && die "${rel} already exists — refusing to overwrite. Move it aside first."
  mkdir -p "$(dirname "${abs}")"
  local tmp
  tmp="$(mktemp "${abs}.XXXXXX")"
  if sops --encrypt --filename-override "${rel}" /dev/stdin > "${tmp}"; then
    mv "${tmp}" "${abs}"
    ok "wrote ${rel}"
  else
    rm -f "${tmp}"
    die "sops failed to encrypt ${rel} — nothing was written"
  fi
}

status() {
  preflight
  local rc=0
  log "server: ${BAO_ADDR}"

  # "exists" was never the question. The policy names ONE path, and when the
  # canary moved (the shared/ -> third-party-tokens/ reorganisation) the policy
  # kept granting the old one -- so it existed, reported green, and granted a
  # path that had been destroyed. Check the grant, not the object.
  local policy
  if policy="$(bao policy read restore-test 2>/dev/null)"; then
    if grep -qF "path \"${CANARY_PATH}\"" <<<"${policy}"; then
      ok "policy restore-test grants ${CANARY_PATH}"
    else
      warn "policy restore-test does NOT grant ${CANARY_PATH}"
      warn "  it grants: $(grep -o 'path "[^"]*"' <<<"${policy}" | tr '\n' ' ')"
      warn "  the monthly restore test will fail at the canary read — re-run 'init' with an admin token"
      rc=1
    fi
  else
    warn "policy restore-test missing (or this token cannot read it — init needs admin)"
    rc=1
  fi

  if bao read auth/approle/role/restore-test >/dev/null 2>&1; then ok "approle role restore-test exists"; else warn "approle role restore-test missing"; rc=1; fi
  if [[ -f "${REPO_ROOT}/${APPROLE_FILE}" ]]; then ok "${APPROLE_FILE} exists"; else warn "${APPROLE_FILE} not written yet"; rc=1; fi
  return "${rc}"
}

init() {
  preflight
  [[ -n "${BAO_TOKEN:-}" ]] || die "BAO_TOKEN is not set — needs the admin policy (see header)"

  # Read-only on the one canary path, nothing else. The restored copy this
  # role is used against contains every estate secret; the role must not.
  #
  # WRITTEN UNCONDITIONALLY, and that is the fix rather than an oversight.
  # This used to be guarded by `if bao policy read restore-test; then ok
  # "already exists"`, which made the script unable to change a policy it had
  # already written. When the canary moved from
  # secrets/data/shared/cloudflare-<root-domain-slug> to
  # secrets/data/third-party-tokens/cloudflare/<root-domain-slug>, re-running `init`
  # printed a green "already exists" and repointed nothing; the live policy went
  # on granting a path that the reorganisation then destroyed, leaving the role
  # able to read NOTHING (404 on the old path, 403 on the new one) while every
  # line of this script's output stayed green.
  #
  # `bao policy write` is a PUT, so writing every time is idempotent and
  # self-healing: the script becomes the source of truth for the policy instead
  # of a one-shot that can only ever create it.
  bao policy write restore-test - >/dev/null <<EOF
# Monthly restore test (bootstrap/RUNBOOK.md Scenario D): the single
# canary read that proves a restored dump serves secrets. Deliberately not a
# path glob — widening this widens what a leaked cluster Secret can read.
path "${CANARY_PATH}" {
  capabilities = ["read"]
}
EOF
  ok "wrote policy restore-test (read on ${CANARY_PATH})"

  # Same reasoning, same PUT semantics. Re-writing the role does NOT invalidate
  # issued secret_ids -- which matters here more than anywhere, because the
  # credential has to keep working inside months-old dumps. Minting is the
  # irreversible half and stays guarded, below.
  bao write auth/approle/role/restore-test \
    token_policies="restore-test" \
    token_ttl=15m token_max_ttl=1h \
    secret_id_ttl=0 secret_id_num_uses=0 >/dev/null
  ok "wrote approle role restore-test"

  if [[ -f "${REPO_ROOT}/${APPROLE_FILE}" ]]; then
    warn "${APPROLE_FILE} exists — leaving it alone. Delete it first to mint fresh credentials."
  else
    local role_id secret_id
    role_id="$(bao read -field=role_id auth/approle/role/restore-test/role-id)"
    secret_id="$(bao write -f -field=secret_id auth/approle/role/restore-test/secret-id)"
    [[ -n "${role_id}" && -n "${secret_id}" ]] || die "failed to mint approle credentials"

    {
      printf '# AppRole for the monthly restore test (RUNBOOK Scenario D). Policy:\n'
      printf '# restore-test — read on %s only.\n' "${CANARY_PATH}"
      printf '# The applied copy lives in this repo at\n'
      printf '# kubernetes/apps/kube-system/openbao-replica/secret.sops.yaml; if this is\n'
      printf '# ever re-minted, update both in the same sitting.\n'
      printf 'role_id: "%s"\n' "${role_id}"
      printf 'secret_id: "%s"\n' "${secret_id}"
    } | seal_to "${APPROLE_FILE}"

    log ""
    log "Now copy the credentials into the applied copy (from this repo root;"
    log "sops set takes a JSON-encoded value, hence the escaped quotes):"
    log "  rid=\"\$(sops -d --extract '[\"role_id\"]' ${APPROLE_FILE})\""
    log "  sid=\"\$(sops -d --extract '[\"secret_id\"]' ${APPROLE_FILE})\""
    log "  sops set kubernetes/apps/kube-system/openbao-replica/secret.sops.yaml '[\"stringData\"][\"role-id\"]' \"\\\"\$rid\\\"\""
    log "  sops set kubernetes/apps/kube-system/openbao-replica/secret.sops.yaml '[\"stringData\"][\"secret-id\"]' \"\\\"\$sid\\\"\""
    unset role_id secret_id
  fi

  ok "done"
}

case "${1:-}" in
  status) status ;;
  init)   init ;;
  *) die "usage: $(basename "$0") status|init" ;;
esac
