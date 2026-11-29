"""Keep Technitium's "Query Logs (PostgreSQL)" app installed and configured.

Runs against the cluster primary; Technitium's cluster sync carries the app
and its dnsApp.config to every other node. Idempotent: it only installs when
the app is missing and only writes the config when it differs, so a run with
nothing to do changes nothing. See ../query-logs-sync.yaml for why this is a
CronJob and not a Pulumi resource.

Never prints the connection string or the token.
"""

import json
import os
import sys
import urllib.parse
import urllib.request

BASE_URL = f"https://{os.environ['TECHNITIUM_HOST']}"
TOKEN = os.environ["TECHNITIUM_TOKEN"]
APP_NAME = os.environ.get("APP_NAME", "Query Logs (PostgreSQL)")
REQUEST_TIMEOUT_SECONDS = 120


def quote_value(value: str) -> str:
    """Quote a value for an Npgsql connection string (DbConnectionStringBuilder rules)."""
    if not any(c in value for c in ';="\' '):
        return value
    return '"' + value.replace('"', '""') + '"'


def desired_config() -> dict:
    connection = "; ".join(
        [
            f"Server={quote_value(os.environ['PG_HOST'])}",
            f"Port={os.environ.get('PG_PORT', '5432')}",
            f"Username={quote_value(os.environ['PG_USERNAME'])}",
            f"Password={quote_value(os.environ['PG_PASSWORD'])}",
            "SSL Mode=Require",
            "Trust Server Certificate=true",
        ]
    ) + ";"
    return {
        "enableLogging": True,
        "maxQueueSize": 1000000,
        "maxLogDays": int(os.environ.get("MAX_LOG_DAYS", "30")),
        "maxLogRecords": 0,
        # The app appends `Database=` itself and rejects a connection string
        # that already names one.
        "databaseName": os.environ["PG_DATABASE"],
        "connectionString": connection,
    }


def call(path: str, params: dict | None = None, form: dict | None = None) -> dict:
    url = f"{BASE_URL}/api/{path}"
    if params:
        url += "?" + urllib.parse.urlencode(params)
    headers = {"Authorization": f"Bearer {TOKEN}", "Accept": "application/json"}
    body = None
    if form is not None:
        body = urllib.parse.urlencode(form).encode()
        headers["Content-Type"] = "application/x-www-form-urlencoded"
    request = urllib.request.Request(url, data=body, headers=headers, method="POST" if body is not None else "GET")
    with urllib.request.urlopen(request, timeout=REQUEST_TIMEOUT_SECONDS) as response:
        payload = json.load(response)
    if payload.get("status") != "ok":
        raise RuntimeError(f"{path}: {payload.get('status')}: {payload.get('errorMessage')}")
    return payload.get("response") or {}


def ensure_installed() -> None:
    installed = call("apps/list").get("apps", [])
    if any(app.get("name") == APP_NAME for app in installed):
        print(f"'{APP_NAME}' is installed")
        return
    store = call("apps/listStoreApps").get("storeApps", [])
    entry = next((app for app in store if app.get("name") == APP_NAME), None)
    if entry is None:
        raise RuntimeError(f"'{APP_NAME}' is not in the Technitium app store")
    call("apps/downloadAndInstall", params={"name": APP_NAME, "url": entry["url"]})
    print(f"installed '{APP_NAME}' {entry.get('version', '')}".rstrip())


def ensure_config() -> None:
    want = desired_config()
    raw = call("apps/config/get", params={"name": APP_NAME}).get("config") or "{}"
    try:
        have = json.loads(raw)
    except json.JSONDecodeError:
        have = {}
    if have == want:
        print("config is current")
        return
    changed = sorted(k for k in set(want) | set(have) if want.get(k) != have.get(k))
    call("apps/config/set", params={"name": APP_NAME}, form={"config": json.dumps(want, indent=2)})
    print(f"config written (changed: {', '.join(changed)})")


def main() -> int:
    try:
        ensure_installed()
        ensure_config()
    except Exception as error:  # noqa: BLE001 -- one line in the job log is the whole interface
        print(f"ERROR: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
