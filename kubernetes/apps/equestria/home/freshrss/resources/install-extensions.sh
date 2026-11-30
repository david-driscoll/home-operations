#!/bin/sh
# Installs the pinned FreshRSS extensions into /var/www/FreshRSS/extensions.
#
# Runs as the `install-extensions` initContainer (curl image) on every pod
# start. The target is the `extensions/` subPath of the app's PVC, so it
# persists: the extensions listed here are overwritten with the pinned copy on
# each start, and anything Extension Manager installs from the settings page is
# left alone and survives restarts.
#
# Enabling them is a separate step (resources/enable-extensions.php, run by
# sync-config), because every one of these is a `user`-type extension: FreshRSS
# only reads them from each user's own config, never from the system config.
#
# A failed download is a warning, not a failure: the copies already on the PVC
# keep working, and the pod must not sit in Init because GitHub is slow.
#
# This file is mounted from a ConfigMap with Flux substitution disabled
# (../kustomization.yaml), so shell variables here are written normally.
set -u

EXT_DIR=/var/www/FreshRSS/extensions
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT

# FreshRSS/Extensions publishes no tags or releases, so it is pinned to a
# commit on main by hand. Bump the SHA to update.
FRESHRSS_EXTENSIONS_SHA=78ade738ffa83804bdf47ff2b4191490f3f096a0
FRESHRSS_EXTENSIONS_DIRS="xExtension-Webhook xExtension-TitleWrap xExtension-showFeedID xExtension-ReadingTime xExtension-QuickCollapse xExtension-ImageProxy xExtension-ColorfulList"

# renovate: datasource=github-tags depName=featurecreep-cron/freshrss-extensions
FEATURECREEP_VERSION=v0.7.1
FEATURECREEP_DIRS="xExtension-ExtensionManager xExtension-RecentlyRead xExtension-RightClickActions xExtension-StickyReader xExtension-SilentRefresh"

install_from() {
  url=$1
  shift
  name=$(basename "$url")
  mkdir -p "$WORK/$name"
  if ! curl -fsSL --retry 3 --max-time 120 -o "$WORK/$name.tgz" "$url"; then
    echo "WARN: could not download $url; keeping the extensions already installed"
    return 0
  fi
  if ! tar -xzf "$WORK/$name.tgz" -C "$WORK/$name"; then
    echo "WARN: could not unpack $url; keeping the extensions already installed"
    return 0
  fi
  for dir in "$@"; do
    # The tarball has one top-level directory (<repo>-<ref>/).
    src=$(find "$WORK/$name" -mindepth 2 -maxdepth 2 -type d -name "$dir" | head -n 1)
    if [ -z "$src" ] || [ ! -f "$src/metadata.json" ]; then
      echo "WARN: $dir not found in $url"
      continue
    fi
    rm -rf "${EXT_DIR:?}/$dir.new"
    cp -R "$src" "$EXT_DIR/$dir.new"
    rm -rf "${EXT_DIR:?}/$dir"
    mv "$EXT_DIR/$dir.new" "$EXT_DIR/$dir"
    echo "installed $dir from $url"
  done
}

mkdir -p "$EXT_DIR"

# shellcheck disable=SC2086 # the dir lists are meant to split
install_from "https://codeload.github.com/FreshRSS/Extensions/tar.gz/$FRESHRSS_EXTENSIONS_SHA" $FRESHRSS_EXTENSIONS_DIRS
# shellcheck disable=SC2086
install_from "https://codeload.github.com/featurecreep-cron/freshrss-extensions/tar.gz/refs/tags/$FEATURECREEP_VERSION" $FEATURECREEP_DIRS

exit 0
