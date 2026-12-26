# TrueNAS exporter

`truenas-exporter` in `observability` reads spike, the TrueNAS VM on
twilight-sparkle, over its API and serves `truenas_*` metrics: pools, disks,
datasets, scheduled tasks, services, apps, TrueNAS's own alerts and available
updates. Nothing is installed on spike. The alerts are in
`kubernetes/apps/observability/truenas-exporter/prometheusrule.yaml`.

spike is not in PatchMon: TrueNAS disables `apt`, and PatchMon's agent drops its
whole report without it. `TrueNASUpdateAvailable` covers updates instead.

The exporter supports TrueNAS 25.10 and later.

## Create the API key

By hand, once. The key has the rights of its user, so do not reuse Pulumi's
(`clusters/spike/truenas-credentials`), which can change the NAS.

1. On spike, Credentials -> Users -> Add. Username `prometheus`, password
   disabled, shell `nologin`, SMB access off, and the auxiliary group
   `truenas_readonly_administrators`.
2. Add an API key for that user and copy it. It is shown once.
3. Write it to OpenBao:

```bash
bao kv put secrets/clusters/spike/truenas-exporter \
  username=prometheus api_key=...
bao kv metadata put \
  -custom-metadata=contains_secrets=true \
  -custom-metadata=concealed_fields=api_key \
  secrets/clusters/spike/truenas-exporter
```

External Secrets picks up a new key within the hour, and Reloader restarts the
pod.

## Troubleshooting

| Symptom | Cause |
| --- | --- |
| Pod in `CreateContainerConfigError` | The key is not in OpenBao yet |
| `truenas_up` is 0 | Read the pod's log. A revoked key, an expired one and a certificate it cannot verify are each named there |
