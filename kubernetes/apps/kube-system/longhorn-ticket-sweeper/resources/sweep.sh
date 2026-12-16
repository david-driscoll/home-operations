#!/bin/sh
set -eu
# Removes orphaned `snapshot-controller` attachment tickets from
# Longhorn VolumeAttachments.
#
# Longhorn's snapshot controller adds a ticket named
# `snapshot-controller-<Snapshot CR name>` to keep a volume
# attached while it works on that snapshot, and is meant to
# remove it afterwards. It does not always (longhorn/longhorn#13049,
# closed wontfix; still present in 1.13.0): the Snapshot CR goes
# away and the ticket stays. VolSync's snapshot-and-clone cycle
# leaves a few of these behind every day.
#
# An orphaned ticket is harmless while a pod has the volume
# mounted. It bites on a node drain: the pod leaves, the ticket
# keeps the volume attached to the node, Longhorn therefore keeps
# the instance-manager PodDisruptionBudget at zero allowed
# disruptions, and the drain times out evicting that pod. That
# failed the Talos v1.14.7 rollout on its last node (2026-12-11,
# the kometa volume on shining-armor) and left the node cordoned
# with three strict-local database pods Pending for eight hours.
#
# A ticket is removed only when ALL of these hold:
#   * its type is `snapshot-controller` -- CSI, share-manager and
#     every other ticket type are never touched;
#   * no Snapshot CR is named after it;
#   * it has been satisfied for at least MIN_AGE_SECONDS.
# Removing one that qualifies cannot detach a volume in use: a
# mounted volume also holds a `csi-attacher` ticket, which stays.

# In-cluster auth, spelled out rather than auto-detected -- see
# the same block in ../vsc-retention/helmrelease.yaml for why.
SA=/var/run/secrets/kubernetes.io/serviceaccount
[ -r "$SA/token" ] || { echo "No service-account token at $SA" >&2; exit 1; }
export KUBECONFIG=/tmp/kubeconfig
cat > "$KUBECONFIG" <<EOF
apiVersion: v1
kind: Config
clusters:
  - name: in-cluster
    cluster:
      server: https://kubernetes.default.svc
      certificate-authority: $SA/ca.crt
users:
  - name: sa
    user:
      tokenFile: $SA/token
contexts:
  - name: in-cluster
    context: {cluster: in-cluster, user: sa}
current-context: in-cluster
EOF

# Second guard. KEDA only starts this Job while tuppr's phase metric says an
# upgrade is in flight or Failed (../scaledjob.yaml), but that is a metric
# read through Prometheus and can be minutes stale. This reads the object.
#
# It fails OPEN: it skips only when every TalosUpgrade reports `Completed`.
# Any other phase sweeps, and so do a phase this script has never heard of
# and the window where the object is missing (a failed upgrade is restarted
# by deleting it and letting Flux recreate it). A failed list fails the job.
phases=$(kubectl get talosupgrades.tuppr.home-operations.com --request-timeout=60s \
  -o jsonpath='{range .items[*]}{.status.phase}{"\n"}{end}')
if [ -n "$phases" ] && ! printf '%s\n' "$phases" | grep -qvx 'Completed'; then
  echo "Every TalosUpgrade is Completed; nothing to do."
  exit 0
fi
echo "Talos upgrade phase(s): $(printf '%s' "$phases" | tr '\n' ' ')"

NS=longhorn-system
PREFIX=snapshot-controller-
now=$(date -u +%s)

# Tickets FIRST, snapshots second. A snapshot created between the
# two lists then shows up in the second and its ticket reads as
# live; the other order would make a brand-new ticket look
# orphaned. Either list failing fails the job (plain assignment
# under `set -e`) -- an empty snapshot list must never be read as
# "every ticket is orphaned".
tickets=$(kubectl get volumeattachments.longhorn.io -n "$NS" --request-timeout=60s -o json \
  | jq -r --arg p "$PREFIX" '
      .items[]
      | .metadata.name as $vol
      | (.status.attachmentTicketStatuses // {}) as $st
      | (.spec.attachmentTickets // {})
      | to_entries[]
      | select(.value.type == "snapshot-controller")
      | select(.key | startswith($p))
      | [ $vol, .key, (.value.nodeID // "-"),
          ($st[.key].conditions // [] | map(select(.type == "Satisfied")) | .[0].lastTransitionTime // "-") ]
      | @tsv')
snapshots=$(kubectl get snapshots.longhorn.io -n "$NS" --request-timeout=60s -o json \
  | jq -r '.items[].metadata.name')

if [ -z "$tickets" ]; then
  echo "No snapshot-controller tickets."
  exit 0
fi

echo "$tickets" | while IFS="$(printf '\t')" read -r vol id node since; do
  snap=$(printf '%s' "$id" | sed "s/^$PREFIX//")
  if printf '%s\n' "$snapshots" | grep -qxF -- "$snap"; then
    continue
  fi
  # No timestamp means Longhorn has not processed the ticket yet.
  if [ "$since" = "-" ]; then
    echo "Skipping $id on $vol: no Satisfied timestamp yet"
    continue
  fi
  age=$(( now - $(jq -rn --arg t "$since" '$t | fromdateiso8601') ))
  if [ "$age" -lt "$MIN_AGE_SECONDS" ]; then
    echo "Skipping $id on $vol: orphaned for only $age s"
    continue
  fi
  echo "Removing orphaned ticket $id from $vol (node $node, no Snapshot named $snap, age $age s)"
  # `test` pins the patch to the ticket that was inspected: if it
  # was replaced or already removed, the patch fails and the next
  # run looks again.
  kubectl patch volumeattachments.longhorn.io -n "$NS" "$vol" --request-timeout=60s --type=json \
    -p "[{\"op\":\"test\",\"path\":\"/spec/attachmentTickets/$id/type\",\"value\":\"snapshot-controller\"},{\"op\":\"remove\",\"path\":\"/spec/attachmentTickets/$id\"}]" \
    || echo "Patch failed for $id on $vol; leaving it for the next run" >&2
done
echo "Done."
