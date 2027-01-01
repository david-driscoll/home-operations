# The system disk, as an UnattendedInstallConfig (Talos 1.14; the deprecated
# `.machine.install` this used to be is mutually exclusive with it).
#
# TOPF injects this document itself, AHEAD of every patch: the installer image
# (factory.talos.dev/metal-installer/<schematic>:<talosVersion>, from the node's
# `schematicId` and topf.yaml's `talosVersion`), `wipe: false`, and a default
# selector of `disk.dev_path == "/dev/sda"`. This patch only replaces the
# selector with the node's `installDisk` from topf.yaml. Do not restate the
# image here: TOPF reads it back out of the rendered config to decide what
# `topf upgrade` would install.
#
# Install config is only read when Talos installs or upgrades. A new schematic
# reaches a node only when this image is applied AND the node is reinstalled from
# it. tuppr's TalosUpgrade installs the node's RUNNING schematic, and refuses to
# upgrade a node whose configured install image does not embed it (unless the
# node carries tuppr's factory-url annotation). So do not apply a changed
# schematic to a node without reinstalling it before the next upgrade.
apiVersion: v1alpha1
kind: UnattendedInstallConfig
provisioning:
  diskSelector:
    match: {{ .Node.Data.installDisk | squote }}
