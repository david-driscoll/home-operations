# etcd settings, in the form the node's Talos version accepts. 1.14 takes them
# as `.cluster.etcd` in v1alpha1; 1.15 generates an EtcdMemberConfig document,
# which cannot be combined with `.cluster.etcd`, and a 1.14 talosctl rejects the
# document ("not registered"). RuntimeData.TalosVersion is what the node runs,
# filled when TOPF talks to it; offline it is empty and topf.yaml's talosVersion
# is used. Keep the 1.14 branch until a rollback to 1.14 is no longer wanted
# (docs/plans/talos-1.15-upgrade.md).
#
# The two branches carry the same settings; each one is explained beside it in
# the EtcdMemberConfig branch. Change both together.
{{- $v := .Node.RuntimeData.TalosVersion | default .TalosVersion | trimPrefix "v" }}
{{- if hasPrefix "1.14." $v }}
cluster:
  etcd:
    extraArgs:
      listen-metrics-urls: http://0.0.0.0:2381
      quota-backend-bytes: 4294967296
      election-timeout: 5000
    advertisedSubnets:
      - 10.10.0.0/16
      - "!10.10.255.10/32"
{{- else }}
apiVersion: v1alpha1
kind: EtcdMemberConfig
# The extraArgs numbers are written as strings, the type EtcdMemberConfig gives
# these values. TOPF 0.7.0 renders the same config either way.
extraArgs:
  # Keeps etcd metrics on 2381. Talos 1.14 split etcd's HTTP endpoints onto
  # a new port 2383 (they used to share the 2379 client port), but an
  # explicit listen-metrics-urls overrides that default -- verified on all
  # three control planes after the 1.14.1 rollout: 2381 serves /metrics and
  # 2383 is closed. Nothing in the Prometheus scrape config had to change.
  listen-metrics-urls: http://0.0.0.0:2381
  quota-backend-bytes: "4294967296"
  election-timeout: "5000"
# The exclusion is the Authentik VIP, which keepalived
# (kubernetes/apps/network/authentik-vip) puts on one control plane's NIC.
# Talos leaves out only its own VIP, so without this the node holding it
# advertises it as an etcd peer URL, and when the VIP moves the new holder
# fails MemberUpdate every minute (2026-11-23).
advertisedSubnets:
  - 10.10.0.0/16
  - "!10.10.255.10/32"
{{- end }}
