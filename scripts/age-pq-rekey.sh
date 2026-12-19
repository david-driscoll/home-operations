#!/usr/bin/env bash
# Move the estate's SOPS files from classic X25519 age keys to post-quantum
# (ML-KEM-768 + X25519) ones, in three steps that can each be committed and
# checked before the next:
#
#   scripts/age-pq-rekey.sh stage      # new keys; files readable by old AND new
#   scripts/age-pq-rekey.sh cluster    # give Flux and the pods the new estate key
#   scripts/age-pq-rekey.sh finalize   # drop the classic recipients
#   scripts/age-pq-rekey.sh verify     # which key opens which file, any time
#
# Run it under mise from the repo root (`mise x -- scripts/age-pq-rekey.sh …`)
# on a machine where `op` is signed in. It cannot run in a sandboxed agent
# session: 1Password is unreachable there.
#
# There are two keys, as before, and each classic one gets a post-quantum twin:
#
#   estate    decrypts everything, and is what Flux and the agent pods hold
#             (kubernetes/flux/meta/sops-age.sops.yaml, key `age.agekey`)
#   personal  the operator's own
#
# The private halves live in 1Password and nowhere on disk; this script only
# holds them in memory. An item that already exists is REUSED, never
# overwritten, so pointing PERSONAL_ITEM at a key you already have makes that
# key the personal recipient.
#
#   OP_VAULT        1Password vault                        (default Development)
#   ESTATE_ITEM     new estate key item                    (default age.estate.pq.key)
#   PERSONAL_ITEM   new personal key item                  (default age.pq.key)
#   OLD_KEY_ITEM    item holding a CURRENT classic key     (default age.key)
#
# Each item is an API Credential whose `credential` field is the one
# AGE-SECRET-KEY line.
#
# What `stage` does not give you: the classic recipients are still on every
# file, so a file is only as strong as the classic key until `finalize`. And
# this repo is public, so every past commit keeps a classically-encrypted copy
# of what the files held then. Post-quantum protection for those values comes
# only from rotating the values themselves after `finalize`.
#
# Do not hand-edit or format a *.sops.yaml around this (bootstrap/INVENTORY.md).
set -euo pipefail

OP_VAULT="${OP_VAULT:-Development}"
ESTATE_ITEM="${ESTATE_ITEM:-age.estate.pq.key}"
PERSONAL_ITEM="${PERSONAL_ITEM:-age.pq.key}"
OLD_KEY_ITEM="${OLD_KEY_ITEM:-age.key}"

# The classic recipients being retired (docs/cluster-consolidation/06-age-key-consolidation.md).
OLD_ESTATE="${OLD_ESTATE:-age1eurl2t7pepw66guv8m7lxh5fjhs4t4frsntqjp08lmypwudlsp7qdusgnf}"
OLD_PERSONAL="${OLD_PERSONAL:-age150z0s36kl9vud8728c5e4zqq6nmyywekk76rwvjclcsfc8mrxuuqr0qfg6}"

CLUSTER_KEY_FILE="kubernetes/flux/meta/sops-age.sops.yaml"
CLUSTER_KEY_PATH='["stringData"]["age.agekey"]'

die() { printf 'age-pq-rekey: %s\n' "$*" >&2; exit 1; }
say() { printf '%s\n' "$*"; }

cd "$(git rev-parse --show-toplevel)"
export SOPS_DISABLE_VERSION_CHECK=1

for tool in sops age-keygen op jq git; do
  command -v "$tool" >/dev/null 2>&1 || die "\`$tool\` is not on PATH; run this under mise (mise x -- $0 …)"
done

sops_files() { git ls-files '*.sops.yaml' '*.sops.yml' | grep -vx '\.sops\.yaml'; }

op_has() { op item get "$1" --vault "$OP_VAULT" --format json >/dev/null 2>&1; }
op_key() { op read "op://${OP_VAULT}/$1/credential" | grep -E '^AGE-SECRET-KEY-' | head -n 1; }

# The recipient(s) of the identities on stdin.
recipients_of() { age-keygen -y 2>/dev/null; }

# Store a key as a new item, then read it back and compare public keys, so a
# write that did not land is caught before any file depends on the key.
op_store() {
  local item="$1" key="$2" recipient="$3" stored
  printf '%s' "$key" | jq -Rs --arg title "$item" --arg note "age recipient: ${recipient}" '{
      title: $title,
      category: "API_CREDENTIAL",
      fields: [
        { id: "credential", type: "CONCEALED", label: "credential", value: . },
        { id: "notesPlain", type: "STRING", purpose: "NOTES", label: "notesPlain", value: $note }
      ]
    }' | op item create --vault "$OP_VAULT" - >/dev/null \
    || die "could not create the 1Password item \`$item\` in vault \`$OP_VAULT\`; nothing in the repo was changed"
  stored="$(op_key "$item" | recipients_of)"
  [[ "$stored" == "$recipient" ]] \
    || die "the 1Password item \`$item\` does not read back as the key just generated; nothing in the repo was changed"
}

# Sets <name>_KEY and <name>_RECIPIENT from the item, generating it if absent.
ensure_key() {
  local name="$1" item="$2" key recipient
  if op_has "$item"; then
    key="$(op_key "$item")"
    [[ -n "$key" ]] || die "1Password item \`$item\` exists but its \`credential\` field holds no age key"
    recipient="$(printf '%s\n' "$key" | recipients_of)"
    say "  $name: reusing 1Password item \`$item\`"
  else
    key="$(age-keygen 2>/dev/null | grep -E '^AGE-SECRET-KEY-')"
    recipient="$(printf '%s\n' "$key" | recipients_of)"
    op_store "$item" "$key" "$recipient"
    say "  $name: generated, stored as 1Password item \`$item\`"
  fi
  [[ "$recipient" == age1pq1* ]] \
    || die "\`$item\` is not a post-quantum key (its recipient does not start with age1pq1)"
  printf -v "${name}_KEY" '%s' "$key"
  printf -v "${name}_RECIPIENT" '%s' "$recipient"
}

# Read-only: the two post-quantum keys must already exist.
load_keys() {
  local name item
  for name in ESTATE PERSONAL; do
    item="${name}_ITEM"
    op_has "${!item}" || die "1Password item \`${!item}\` not found in vault \`$OP_VAULT\`; run \`stage\` first"
    ensure_key "$name" "${!item}" >/dev/null
  done
}

# Give sops every identity this run may need, and nothing ambient that could
# hide a missing one: the classic key (item or key file) plus the new keys.
use_identities() {
  local ids="" key
  if op_has "$OLD_KEY_ITEM"; then
    key="$(op_key "$OLD_KEY_ITEM")"
    ids+="${key}"$'\n'
  fi
  if [[ -n "${SOPS_AGE_KEY_FILE:-}" && -f "${SOPS_AGE_KEY_FILE}" ]]; then
    ids+="$(grep -E '^AGE-SECRET-KEY-' "$SOPS_AGE_KEY_FILE")"$'\n'
  fi
  ids+="${ESTATE_KEY:-}"$'\n'"${PERSONAL_KEY:-}"$'\n'
  unset SOPS_AGE_KEY_CMD SOPS_AGE_KEY_FILE
  export SOPS_AGE_KEY="$ids"
}

# Does <file> decrypt with exactly this one identity?
opens_with() {
  ( unset SOPS_AGE_KEY_CMD SOPS_AGE_KEY_FILE; SOPS_AGE_KEY="$1" sops decrypt "$2" >/dev/null 2>&1 )
}

require_all_decrypt() {
  local file failed=0
  while IFS= read -r file; do
    sops decrypt "$file" >/dev/null 2>&1 || { say "  cannot decrypt: $file"; failed=1; }
  done < <(sops_files)
  [[ "$failed" -eq 0 ]] || die "$1"
}

require_pq_opens_all() {
  local file failed=0
  while IFS= read -r file; do
    opens_with "$ESTATE_KEY" "$file" || { say "  estate key cannot open: $file"; failed=1; }
    opens_with "$PERSONAL_KEY" "$file" || { say "  personal key cannot open: $file"; failed=1; }
  done < <(sops_files)
  [[ "$failed" -eq 0 ]] || die "$1"
}

update_keys() {
  local file
  while IFS= read -r file; do
    sops updatekeys --yes "$file" >/dev/null 2>&1 || die "sops updatekeys failed for $file (run it by hand to see why)"
  done < <(sops_files)
}

cluster_identities() { sops decrypt --extract "$CLUSTER_KEY_PATH" "$CLUSTER_KEY_FILE"; }

# Does the cluster's key file hold the post-quantum estate identity?
cluster_has_estate_key() {
  local held
  held="$(cluster_identities | recipients_of)"
  grep -qxF "$ESTATE_RECIPIENT" <<<"$held"
}

set_cluster_identities() {
  printf '%s' "$1" | jq -Rs . | sops set --value-stdin "$CLUSTER_KEY_FILE" "$CLUSTER_KEY_PATH"
}

stage() {
  say "Keys (1Password vault \`$OP_VAULT\`):"
  ensure_key ESTATE "$ESTATE_ITEM"
  ensure_key PERSONAL "$PERSONAL_ITEM"
  [[ "$ESTATE_RECIPIENT" != "$PERSONAL_RECIPIENT" ]] || die "the estate and personal items hold the same key"
  use_identities
  require_all_decrypt "no current key opens the files above. Put a classic key in the 1Password item \`$OLD_KEY_ITEM\` (OLD_KEY_ITEM) or export SOPS_AGE_KEY_FILE, then run \`stage\` again"

  say "Recipients (.sops.yaml):"
  grep -qF "$OLD_PERSONAL" .sops.yaml || die ".sops.yaml no longer lists the classic personal recipient; it is not in the shape \`stage\` expects"
  local recipient added=0
  for recipient in "$ESTATE_RECIPIENT" "$PERSONAL_RECIPIENT"; do
    if grep -qF "$recipient" .sops.yaml; then continue; fi
    # After every line naming the classic personal recipient, at its indent.
    awk -v anchor="$OLD_PERSONAL" -v recipient="$recipient" '
      { print }
      index($0, anchor) { indent = $0; sub(/-.*/, "", indent); print indent "- \"" recipient "\"" }
    ' .sops.yaml >.sops.yaml.new
    command mv -f .sops.yaml.new .sops.yaml
    added=$((added + 1))
  done
  say "  added $added post-quantum recipient(s) to every creation rule"

  say "Re-wrapping the data key of every file (values and MACs are untouched):"
  update_keys
  require_pq_opens_all "some files did not pick up the new recipients"
  require_all_decrypt "a file stopped decrypting after updatekeys; \`git checkout -- .sops.yaml\` and the *.sops.yaml files to undo"
  say "  $(sops_files | wc -l | tr -d ' ') files now open with the classic keys and with each new key alone"
  cat <<EOF

Next:
  1. Point your laptop's key at the new personal key: SOPS_AGE_KEY in
     ~/.config/fnox/config.toml -> op://${OP_VAULT}/${PERSONAL_ITEM}/credential
  2. Review and commit .sops.yaml and the *.sops.yaml files, then push.
     Flux keeps decrypting with the classic key it already has.
  3. Run: scripts/age-pq-rekey.sh cluster
EOF
}

cluster() {
  load_keys
  use_identities
  grep -qF "$ESTATE_RECIPIENT" .sops.yaml || die "the estate key is not a recipient yet; run \`stage\` first"
  local current
  if cluster_has_estate_key; then
    say "$CLUSTER_KEY_FILE already carries the post-quantum estate key."
  else
    current="$(cluster_identities)"
    set_cluster_identities "${current%$'\n'}"$'\n'"${ESTATE_KEY}"$'\n'
    cluster_has_estate_key \
      || die "$CLUSTER_KEY_FILE did not take the new key; \`git checkout -- $CLUSTER_KEY_FILE\` to undo"
    say "Added the post-quantum estate key to $CLUSTER_KEY_FILE, next to the classic one."
  fi
  cat <<EOF

Before you push this, know the one way it can hurt: a kustomize-controller
whose sops predates 3.12 cannot parse a post-quantum identity, and may then
fail to load the whole key file, which stops ALL decryption. Flux applies this
Secret itself, so it could not apply the revert either. The way back is by
hand, from this checkout at the previous commit:

  git show HEAD~1:$CLUSTER_KEY_FILE | sops decrypt --input-type yaml --output-type yaml /dev/stdin | kubectl apply -f -

After pushing, check that Flux still decrypts and that the pods got the key:

  flux reconcile kustomization flux-system --with-source
  flux get kustomizations -A | grep -v True
  kubectl -n flux-system get secret sops-age -o jsonpath='{.data.age\.agekey}' | base64 -d | grep -c AGE-SECRET-KEY

Then prove Flux can read with the new key alone before \`finalize\`: commit a
throwaway Secret encrypted ONLY to the post-quantum estate recipient and watch
it reconcile. \`finalize\` removes the classic key from the cluster, so this is
the check that matters.
EOF
}

finalize() {
  load_keys
  use_identities
  require_pq_opens_all "not every file opens with the new keys alone; run \`stage\` first"
  cluster_has_estate_key \
    || die "$CLUSTER_KEY_FILE does not carry the post-quantum estate key; run \`cluster\` first"

  say "This removes the classic recipients from every file and the classic key"
  say "from the cluster's sops-age Secret. Flux must already have reconciled a"
  say "Secret encrypted only to the post-quantum estate key."
  local answer
  read -r -p "Type finalize to continue: " answer
  [[ "$answer" == "finalize" ]] || die "stopped; nothing was changed"

  grep -vF -e "$OLD_ESTATE" -e "$OLD_PERSONAL" .sops.yaml >.sops.yaml.new
  command mv -f .sops.yaml.new .sops.yaml
  update_keys
  set_cluster_identities "${ESTATE_KEY}"$'\n'
  require_pq_opens_all "a file does not open with the new keys after dropping the classic ones; \`git checkout\` the *.sops.yaml files and .sops.yaml to undo"
  if git grep -lF -e "$OLD_ESTATE" -e "$OLD_PERSONAL" -- '*.sops.yaml' '*.sops.yml' >/dev/null; then
    die "a classic recipient is still present in: $(git grep -lF -e "$OLD_ESTATE" -e "$OLD_PERSONAL" -- '*.sops.yaml' '*.sops.yml' | tr '\n' ' ')"
  fi
  cat <<EOF
Every file now lists only the two post-quantum recipients.

Next:
  1. Commit and push; check Flux as after \`cluster\`.
  2. Update bootstrap/INVENTORY.md §1 and bootstrap/RUNBOOK.md: the estate key
     is the 1Password item \`${ESTATE_ITEM}\`, not an age.key file.
  3. Keep the classic key until every other copy of these files is gone (other
     clones, backups); it still opens every commit before this one.
  4. Rotate the secrets themselves when post-quantum protection of a value
     matters: history holds their classically-encrypted copies.
EOF
}

verify() {
  load_keys
  local old="" file
  if op_has "$OLD_KEY_ITEM"; then old="$(op_key "$OLD_KEY_ITEM")"; fi
  printf '%-8s %-8s %-8s %s\n' classic estate personal file
  while IFS= read -r file; do
    printf '%-8s %-8s %-8s %s\n' \
      "$([[ -n "$old" ]] && opens_with "$old" "$file" && echo yes || echo no)" \
      "$(opens_with "$ESTATE_KEY" "$file" && echo yes || echo no)" \
      "$(opens_with "$PERSONAL_KEY" "$file" && echo yes || echo no)" \
      "$file"
  done < <(sops_files)
}

case "${1:-}" in
  stage | cluster | finalize | verify) "$1" ;;
  *) die "usage: $0 <stage|cluster|finalize|verify> (the header of this file explains each)" ;;
esac
