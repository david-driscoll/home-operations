# u-longhorn: the Longhorn data disk, mounted at /var/mnt/longhorn (the path
# every node's `node.longhorn.io/default-disks-config` annotation names). xfs,
# not grown, 1TB unless the node sets `data.longhornSize`. The disk is the node's `data.longhornDisk` CEL selector in
# topf.yaml -- by model where the node has two NVMe drives, by path elsewhere.
{{- $size := index .Node.Data "longhornSize" | default "1TB" }}
apiVersion: v1alpha1
kind: UserVolumeConfig
name: longhorn
provisioning:
  diskSelector:
    match: {{ .Node.Data.longhornDisk | squote }}
  grow: false
  minSize: {{ $size }}
  maxSize: {{ $size }}
filesystem:
  type: xfs
{{- if index .Node.Data "longhornNoTrim" }}
trim:
  enabled: false
{{- end }}
