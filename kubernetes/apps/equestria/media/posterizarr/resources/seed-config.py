#!/usr/bin/env python3
"""Pin the GitOps-owned parts of Posterizarr's config.json; leave the rest to the UI.

    seed-config.py primary <volume-root>   init container of the Deployment
    seed-config.py plex|silo <config.json> sync CronJob, on its private copy

Posterizarr's backend imports config.json into config.db at every start
(config_database.py, ConfigDB.initialize -> import_from_json, JSON wins), so
writing the file before the app starts is enough for these values to stick.

Upstream allows exactly ONE enabled media server per config
(modules/core/Variables.ps1 exits on more), and its sync modes only copy
Plex -> Jellyfin/Emby/Silo. Jellyfin is the primary here, so the sync job
re-runs Posterizarr against Plex and then Silo with UploadExistingAssets on:
both share the Jellyfin run's /assets (identical "Movies" / "TV Shows" library
names and media folder names), so existing artwork is uploaded as-is and only
items the primary never saw get fresh art.
"""

import json
import os
import shutil
import sys
from pathlib import Path

JELLYFIN_URL = "http://jellyfin.equestria.svc.cluster.local:8096"
PLEX_URL = "http://plex.equestria.svc.cluster.local:32400"
SILO_URL = "http://silo.equestria.svc.cluster.local:8080"

EXAMPLE_CANDIDATES = [Path("/app/config.example.json"), Path("/app/Overlayfiles/config.example.json")]
VOLUME_SUBDIRS = ["config", "assets", "assetsbackup", "manualassets"]

# Applied only when config.json is first created; the UI owns them after that.
FIRST_BOOT_EXCLUDES = {
    "JellyfinPart": ["Recordings", "DVR", "On-Demand", "Music", "Collections", "Books"],
    "PlexPart": ["Music", "DVR"],
    "SiloPart": [],
}


def env(name: str) -> str:
    value = os.environ.get(name, "")
    if not value:
        sys.exit(f"seed-config: {name} is empty -- check the posterizarr-secret ExternalSecret")
    return value


def pin_common(config: dict) -> None:
    api = config.setdefault("ApiPart", {})
    api["tmdbtoken"] = env("POSTERIZARR_TMDB_TOKEN")
    api["FanartTvAPIKey"] = env("POSTERIZARR_FANART_API_KEY")
    api["JellyfinAPIKey"] = env("POSTERIZARR_JELLYFIN_API_KEY")
    api["PlexToken"] = env("POSTERIZARR_PLEX_TOKEN")
    api["SiloAPIKey"] = env("POSTERIZARR_SILO_API_KEY")

    config.setdefault("JellyfinPart", {})["JellyfinUrl"] = JELLYFIN_URL
    config.setdefault("PlexPart", {})["PlexUrl"] = PLEX_URL
    config.setdefault("SiloPart", {})["SiloUrl"] = SILO_URL

    prereq = config.setdefault("PrerequisitePart", {})
    prereq["AssetPath"] = "/assets"
    prereq["BackupPath"] = "/assetsbackup"
    prereq["ManualAssetPath"] = "/manualassets"


def enable_only(config: dict, server: str) -> None:
    config.setdefault("JellyfinPart", {})["UseJellyfin"] = "true" if server == "jellyfin" else "false"
    config.setdefault("PlexPart", {})["UsePlex"] = "true" if server == "plex" else "false"
    config.setdefault("SiloPart", {})["UseSilo"] = "true" if server == "silo" else "false"
    config.setdefault("EmbyPart", {})["UseEmby"] = "false"


def write_atomically(path: Path, config: dict) -> None:
    tmp = path.with_suffix(".json.tmp")
    tmp.write_text(json.dumps(config, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    os.replace(tmp, path)


def primary(volume_root: Path) -> None:
    for subdir in VOLUME_SUBDIRS:
        (volume_root / subdir).mkdir(parents=True, exist_ok=True)

    config_path = volume_root / "config" / "config.json"
    if not config_path.exists():
        example = next((p for p in EXAMPLE_CANDIDATES if p.exists()), None)
        if example is None:
            sys.exit("seed-config: no config.example.json in the image")
        shutil.copyfile(example, config_path)
        config = json.loads(config_path.read_text(encoding="utf-8"))
        for part, libraries in FIRST_BOOT_EXCLUDES.items():
            config.setdefault(part, {})["LibstoExclude"] = libraries
        print(f"seed-config: created {config_path} from {example}")
    else:
        config = json.loads(config_path.read_text(encoding="utf-8"))

    pin_common(config)
    enable_only(config, "jellyfin")
    write_atomically(config_path, config)
    print("seed-config: pinned API keys, server URLs, asset paths; Jellyfin is the only enabled server")


def sync_target(server: str, config_path: Path) -> None:
    config = json.loads(config_path.read_text(encoding="utf-8"))
    pin_common(config)
    enable_only(config, server)
    part = {"plex": "PlexPart", "silo": "SiloPart"}[server]
    # Push the artwork the Jellyfin run already made instead of skipping it.
    config[part]["UploadExistingAssets"] = "true"
    prereq = config["PrerequisitePart"]
    if server == "plex":
        prereq["PlexUpload"] = "true"
    # AssetCleanup deletes assets for items the ENABLED server lacks. On a
    # secondary server that would erase Jellyfin-only artwork from the shared
    # /assets, so it only ever runs on the primary.
    prereq["AssetCleanup"] = "false"
    write_atomically(config_path, config)
    print(f"seed-config: {config_path} now targets {server} only, uploading existing assets")


def main() -> None:
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    mode, target = sys.argv[1], Path(sys.argv[2])
    if mode == "primary":
        primary(target)
    elif mode in ("plex", "silo"):
        sync_target(mode, target)
    else:
        sys.exit(__doc__)


if __name__ == "__main__":
    main()
