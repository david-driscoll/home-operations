#!/usr/bin/env bash
#
# bao-mise-approle.sh — the AppRole that `.config/mise.toml` authenticates with.
#
#   ./scripts/bao-mise-approle.sh create    # first run: role + credentials
#   ./scripts/bao-mise-approle.sh verify    # log in with the sealed file, no writes
#   ./scripts/bao-mise-approle.sh rotate    # new secret_id, then destroy the old one
#   ./scripts/bao-mise-approle.sh migrate   # one-off: move the pair out of the old SOPS file
#
# Until now every `ref+openbao://` value in .config/mise.toml needed a manual
# `eval "$(bootstrap/openbao/pulumi-env.sh)"` first, which mints a
# VAULT_TOKEN out of the `pulumi` AppRole (then in the vault repo, now under
# bootstrap/ here). That works, but it puts a shell-eval between the operator
# and every command, and the token expires mid-session. This role is the same credential shape
# reachable from home-operations alone: the pair is age-encrypted INLINE in
# .config/fnox.toml, as BAO_ROLE_ID / BAO_SECRET_ID, to the recipients of that
# file's [providers.age] (the same two keys as .sops.yaml).
#
# fnox decrypts those two itself (age key only — no OpenBao, no sops), then
# uses them for AppRole login on every OpenBao secret in .config/fnox.toml
# (.config/fnox/openbao.lua). fnox resolves a provider's credential before the
# provider, which is the ordering vals-run used to enforce with two passes.
# Until 2026-12 the pair lived in .config/bao-approle.sops.yaml; `migrate`
# moves an existing one across without minting anything.
#
# ## Policy
#
# `pulumi` — the same policy the operator's pulumi AppRole carries: create/
# read/update/delete/list on secrets/, docs/ and meta/, plus the OIDC auth
# management paths. A separate ROLE rather than a copy of the pulumi
# credential, so this one can be rotated or revoked without touching what the
# Pulumi operator runs as.
#
# Note what that means: the sealed pair in this repo unlocks everything Pulumi
# can reach, so it is exactly as sensitive as vault:pulumi-approle.sops.yaml
# and is protected only by the age key. Rotate it (`rotate`) if a workstation
# with the age key is lost.
#
# ## Requirements
#
# - BAO_ADDR and a PRIVILEGED BAO_TOKEN. Writing auth/approle/role/* is beyond
#   the `pulumi` policy itself, so this needs `admin` — i.e. a root ceremony
#   (bootstrap/openbao/root-ceremony.sh) or an OIDC login in the admin
#   group. Run it, then revoke.
# - To read the pair back (`verify`, `rotate`, and the check after every
#   write): an age identity fnox can find. See [providers.age] in
#   .config/fnox.toml; SOPS_AGE_KEY and SOPS_AGE_KEY_FILE are honoured too.
set -Eeuo pipefail

REPO_ROOT="$(git -C "$(dirname "${BASH_SOURCE[0]}")" rev-parse --show-toplevel)"
readonly REPO_ROOT
readonly ROLE="mise"
readonly POLICY="pulumi"
readonly FNOX_FILE=".config/fnox.toml"
readonly OLD_APPROLE_FILE=".config/bao-approle.sops.yaml"
# What a never-written entry holds (see .config/fnox.toml).
readonly PLACEHOLDER="UNSET-"

log()  { printf '  %s\n' "$*"; }
ok()   { printf '  ✓ %s\n' "$*"; }
warn() { printf '  ! %s\n' "$*" >&2; }
die()  { printf '\nERROR: %s\n' "$*" >&2; exit 1; }

usage() {
  sed -n '3,9p' "${BASH_SOURCE[0]}" >&2
  exit 2
}

# fnox, from .config/ so it finds fnox.toml wherever this was started.
fx() { (cd "${REPO_ROOT}/.config" && fnox "$@"); }

# fnox's age provider does not read the SOPS_* variables; lend it the key a
# machine already carries for sops, unless fnox was given one of its own.
lend_age_key() {
  [[ -z "${FNOX_AGE_KEY:-}" ]] || return 0
  if [[ -n "${SOPS_AGE_KEY:-}" ]]; then
    export FNOX_AGE_KEY="${SOPS_AGE_KEY}"
  elif [[ -z "${FNOX_AGE_KEY_FILE:-}" || ! -r "${FNOX_AGE_KEY_FILE}" ]]; then
    unset FNOX_AGE_KEY_FILE
    if [[ -n "${SOPS_AGE_KEY_FILE:-}" && -r "${SOPS_AGE_KEY_FILE}" ]]; then
      export FNOX_AGE_KEY_FILE="${SOPS_AGE_KEY_FILE}"
    elif [[ -n "${SOPS_AGE_KEY_CMD:-}" ]]; then
      # No key file (a laptop with the key in a password manager): the command
      # sops itself would run.
      local key
      key="$(sh -c "${SOPS_AGE_KEY_CMD}" 2>/dev/null </dev/null)" || key=""
      [[ -z "${key}" ]] || export FNOX_AGE_KEY="${key}"
    fi
  fi
}

# `preflight` for commands that talk to OpenBao, `preflight local` for the
# one that does not (`migrate`).
preflight() {
  local missing=() need=(fnox jq)
  [[ "${1:-}" == "local" ]] && need+=(sops) || need+=(bao)
  for c in "${need[@]}"; do command -v "${c}" >/dev/null || missing+=("${c}"); done
  [[ ${#missing[@]} -eq 0 ]] || die "missing command(s): ${missing[*]}"
  [[ "${1:-}" == "local" || -n "${BAO_ADDR:-}" ]] || die "BAO_ADDR is not set"
  # .config/mise.toml builds BAO_ADDR from the root domain; when that could
  # not be read the address ends in a bare dot and every call fails in DNS.
  [[ "${1:-}" == "local" || "${BAO_ADDR}" != *. ]] \
    || die "BAO_ADDR is '${BAO_ADDR}': the root domain is empty. Why: PRIVATE_NAME_DEBUG=1 scripts/private-name --decrypt ROOT_DOMAIN"
  lend_age_key
  cd "${REPO_ROOT}"
}

# Is NAME an age entry in fnox.toml? `fnox set` on an existing entry keeps its
# provider and `if_missing`; on a missing one it would write plain text.
has_entry() { grep -qE "^$1 = \\{ provider = \"age\"" "${REPO_ROOT}/${FNOX_FILE}"; }
is_placeholder() { grep -qE "^$1 = \\{ provider = \"age\", value = \"${PLACEHOLDER}" "${REPO_ROOT}/${FNOX_FILE}"; }

# Prove the write path works before anything mints a credential — a failure
# after `secret-id` is issued leaves a live credential nobody holds.
write_canary() {
  local name
  for name in BAO_ROLE_ID BAO_SECRET_ID; do
    has_entry "${name}" || die "${FNOX_FILE} has no age entry for ${name} (checked before touching the server)"
    printf 'canary' | fx set "${name}" --provider age --dry-run >/dev/null 2>&1 \
      || die "fnox cannot encrypt ${name} into ${FNOX_FILE} (checked before touching the server) — are the [providers.age] recipients valid?"
  done
  ok "fnox can encrypt into ${FNOX_FILE}"
}

# Decrypt one of the pair. Dies with the reason rather than returning empty.
extract() {
  local name="$1" value
  is_placeholder "${name}" && die "${name} has never been written to ${FNOX_FILE} — run 'create' (or 'migrate')"
  value="$(fx get "${name}" 2>/dev/null)" \
    || die "could not decrypt ${name} from ${FNOX_FILE} — does fnox have an age identity for [providers.age]?"
  [[ -n "${value}" ]] || die "${name} is empty in ${FNOX_FILE}"
  printf '%s' "${value}"
}

# Encrypt the pair into fnox.toml, then read both back. Values travel on
# stdin only: never argv, never a file. Encrypting needs no key, so the
# read-back is what proves the result is usable before anything relies on it.
seal_credentials() {
  local role_id="$1" secret_id="$2"
  printf '%s' "${role_id}" | fx set BAO_ROLE_ID --provider age >/dev/null \
    || die "fnox failed to write BAO_ROLE_ID — ${FNOX_FILE} still holds the previous pair"
  printf '%s' "${secret_id}" | fx set BAO_SECRET_ID --provider age >/dev/null \
    || die "fnox failed to write BAO_SECRET_ID — ${FNOX_FILE} holds the new role_id with the previous secret_id"
  [[ "$(extract BAO_ROLE_ID)" == "${role_id}" && "$(extract BAO_SECRET_ID)" == "${secret_id}" ]] \
    || die "the pair was written to ${FNOX_FILE} but does not read back"
  ok "wrote BAO_ROLE_ID and BAO_SECRET_ID to ${FNOX_FILE}"
}

require_privileged_token() {
  [[ -n "${BAO_TOKEN:-}" ]] || die "BAO_TOKEN is not set — this needs an admin token (root ceremony or OIDC admin login)"
  bao token lookup >/dev/null 2>&1 || die "BAO_TOKEN is not valid against ${BAO_ADDR}"
  # Ask the server rather than parsing policy names: a token can reach this
  # path through admin, a root token, or any future policy, and guessing which
  # is how a check like this ends up rejecting a credential that works.
  local caps
  caps="$(bao write -field=capabilities sys/capabilities-self paths="auth/approle/role/${ROLE}" 2>/dev/null || true)"
  case "${caps}" in
    *root* | *create* | *update*) ok "token can write auth/approle/role/${ROLE}" ;;
    *) die "BAO_TOKEN cannot write auth/approle/role/${ROLE} (capabilities: ${caps:-none}) — needs admin" ;;
  esac
}

ensure_role() {
  bao policy read "${POLICY}" >/dev/null 2>&1 \
    || die "policy '${POLICY}' does not exist on ${BAO_ADDR} — binding a role to a missing policy yields a token that can read nothing"

  if bao read "auth/approle/role/${ROLE}" >/dev/null 2>&1; then
    ok "approle role ${ROLE} already exists"
    return
  fi
  # TTLs match the operator's pulumi role: a long-lived secret_id because
  # nothing is resident to renew one between runs, and short TOKEN lifetimes
  # because each command logs in afresh.
  bao write "auth/approle/role/${ROLE}" \
    token_policies="${POLICY}" \
    token_ttl=1h token_max_ttl=4h \
    secret_id_ttl=0 secret_id_num_uses=0 >/dev/null
  ok "wrote approle role ${ROLE} (policy ${POLICY})"
}

cmd_create() {
  preflight
  [[ ! -e "${REPO_ROOT}/${OLD_APPROLE_FILE}" ]] \
    || die "${OLD_APPROLE_FILE} still exists — run 'migrate' to move that pair into ${FNOX_FILE}"
  is_placeholder BAO_SECRET_ID \
    || die "${FNOX_FILE} already holds a pair — use 'rotate' to replace its secret_id"
  require_privileged_token
  write_canary
  ensure_role

  local role_id secret_id
  role_id="$(bao read -field=role_id "auth/approle/role/${ROLE}/role-id")"
  secret_id="$(bao write -f -field=secret_id "auth/approle/role/${ROLE}/secret-id")"
  [[ -n "${role_id}" && -n "${secret_id}" ]] || die "failed to mint approle credentials"
  seal_credentials "${role_id}" "${secret_id}"
  unset secret_id

  cat <<'NEXT'

Done. Next:
  1. Commit .config/fnox.toml (the pair is encrypted; the age key stays out of git).
  2. Revoke the admin token you ran this with: bao token revoke -self
  3. Check it: ./scripts/bao-mise-approle.sh verify
  4. Use it: fnox exec -- pulumi preview
     — no `eval "$(bootstrap/openbao/pulumi-env.sh)"` needed any more.
NEXT
}

cmd_verify() {
  preflight
  local role_id secret_id token
  role_id="$(extract BAO_ROLE_ID)"
  secret_id="$(extract BAO_SECRET_ID)"

  # Log in with the sealed credential exactly as fnox will, rather than with
  # whatever BAO_TOKEN happens to be exported — the point is to test the pair.
  # bao's own message is kept (it names the cause and never echoes the
  # credential): "invalid role or secret ID" means the pair is stale, anything
  # else (DNS, TLS, a sealed or unreachable server) means it was never tested.
  local err
  err="$(mktemp "${TMPDIR:-/tmp}/bao-login.XXXXXX")"
  if ! token="$(bao write -field=token auth/approle/login role_id="${role_id}" secret_id="${secret_id}" 2>"${err}")"; then
    local why
    why="$(tr -s '[:space:]' ' ' <"${err}")"
    rm -f "${err}"
    case "${why}" in
      *"invalid role or secret ID"* | *"invalid secret id"*)
        die "AppRole login to ${BAO_ADDR} was refused: the secret_id is no longer valid (destroyed by a rotate elsewhere?). Re-run 'rotate'." ;;
      *) die "AppRole login to ${BAO_ADDR} did not complete, so the pair was NOT tested: ${why:-no error text from bao}" ;;
    esac
  fi
  rm -f "${err}"
  ok "login succeeded (role_id ${role_id:0:8}…)"
  BAO_TOKEN="${token}" bao token lookup -format=json \
    | jq -r '"  ✓ policies: \(.data.policies | join(", "))  ttl: \(.data.ttl)s"'
  BAO_TOKEN="${token}" bao token revoke -self >/dev/null 2>&1 \
    && ok "revoked the test token"
}

cmd_rotate() {
  preflight
  require_privileged_token
  write_canary
  ensure_role

  local old_secret_id role_id new_secret_id
  old_secret_id="$(extract BAO_SECRET_ID)"
  role_id="$(bao read -field=role_id "auth/approle/role/${ROLE}/role-id")"
  new_secret_id="$(bao write -f -field=secret_id "auth/approle/role/${ROLE}/secret-id")"
  [[ -n "${role_id}" && -n "${new_secret_id}" ]] || die "failed to mint a new secret_id"

  # Order matters: seal the new credential (and read it back) BEFORE
  # destroying the old one, so a failure anywhere leaves a working credential
  # on disk rather than none.
  seal_credentials "${role_id}" "${new_secret_id}"
  unset new_secret_id

  if bao write "auth/approle/role/${ROLE}/secret-id/destroy" secret_id="${old_secret_id}" >/dev/null 2>&1; then
    ok "destroyed the previous secret_id"
  else
    warn "could not destroy the previous secret_id — it stays valid. Destroy it by hand:"
    warn "  bao list auth/approle/role/${ROLE}/secret-id"
  fi
  unset old_secret_id
  log "Commit the updated ${FNOX_FILE}, then revoke your admin token."
}

# One-off: the pair used to be its own SOPS file. Same credential, new home;
# nothing is minted and OpenBao is not contacted.
cmd_migrate() {
  preflight local
  local old="${REPO_ROOT}/${OLD_APPROLE_FILE}" role_id secret_id
  [[ -f "${old}" ]] || die "${OLD_APPROLE_FILE} not found — nothing to migrate"
  has_entry BAO_ROLE_ID && has_entry BAO_SECRET_ID || die "${FNOX_FILE} has no age entries for the pair"
  role_id="$(sops --decrypt --extract '["role_id"]' "${old}")" || die "could not decrypt ${OLD_APPROLE_FILE}"
  secret_id="$(sops --decrypt --extract '["secret_id"]' "${old}")" || die "could not decrypt ${OLD_APPROLE_FILE}"
  [[ -n "${role_id}" && -n "${secret_id}" ]] || die "${OLD_APPROLE_FILE} is missing role_id or secret_id"
  seal_credentials "${role_id}" "${secret_id}"
  unset secret_id
  # Only now, with the pair proven readable from its new home.
  rm -f "${old}"
  ok "removed ${OLD_APPROLE_FILE}"
  log "Check it against the server: ./scripts/bao-mise-approle.sh verify"
  log "Then commit ${FNOX_FILE} and the removal of ${OLD_APPROLE_FILE}."
}

case "${1:-}" in
  migrate) cmd_migrate ;;
  create) cmd_create ;;
  verify) cmd_verify ;;
  rotate) cmd_rotate ;;
  *) usage ;;
esac
