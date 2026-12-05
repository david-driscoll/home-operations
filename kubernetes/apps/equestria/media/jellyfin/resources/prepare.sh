#!/bin/sh
# Production Jellyfin's init container. Runs before Jellyfin on EVERY start, in
# the official postgres:<major>-trixie image (the same Debian release as the
# stock Jellyfin image, which is what makes step 1 work). Two jobs, both for the
# BORNIOS PostgreSQL Database Provider plugin:
#
#   1. Hand Jellyfin a PostgreSQL client. The provider shells out to pg_dump
#      before every Jellyfin migration that asks for a backup -- i.e. on
#      Renovate bumps -- and a missing pg_dump is a FATAL startup error, not a
#      skipped backup (BORNIOS/Jellyfin-Database-Providers-Postgres#5). The
#      stock image ships no client, so one is copied into an emptyDir that the
#      Jellyfin container mounts at /usr/lib/postgresql -- the root the plugin
#      auto-detects (<root>/<major>/bin/pg_dump), so no PgBinPath setting.
#
#   2. Keep the provider's connection string current. OpenBao rotates the
#      password every 30 days; the provider reads it from database.xml (and the
#      dashboard from the plugin's own settings XML), so both are rewritten from
#      POSTGRES_CONNECTION_STRING on each start. Reloader restarts the pod when
#      the Secret changes, which is what makes this run.
#
# This is ../jellyfin-pg/resources/prepare.sh without its one-time hostname
# fix-ups: those exist because that instance is a clone of this one. Keep the
# two in step when changing either.
#
# ⚠️ THIS SCRIPT NEVER MOVES THE SERVER TO POSTGRESQL. What does is the
# `database-xml` Secret mount in ../helmrelease.yaml, which lays a database.xml
# naming the plugin provider over the one on this volume -- in the jellyfin
# container only. This container sees the volume's own file, which stays the
# SQLite one, so step 2 normally touches nothing but the plugin's settings XML.
# The database.xml branch below is for a volume where someone pressed the
# plugin's "Activate" anyway.
#
# No Flux substitution happens in this file (the ConfigMap is generated with
# substitute: disabled). Anything cluster-specific arrives as an env var.
set -eu

: "${PG_MAJOR:?the postgres image sets PG_MAJOR}"

CONFIG=/config
DATABASE_XML="$CONFIG/config/database.xml"
PLUGIN_XML="$CONFIG/plugins/configurations/Jellyfin.Database.Providers.Postgres.xml"

# ---------------------------------------------------------------------------
# 1. PostgreSQL client
# ---------------------------------------------------------------------------
# Inside the Jellyfin container this directory IS /usr/lib/postgresql/<major>.
# Only <major>/ may sit at the top: the plugin walks every directory under
# /usr/lib/postgresql looking for bin/pg_dump.
client="/pgclient/$PG_MAJOR"
seen="/pgclient/.ldd"
mkdir -p "$client/bin" "$client/libexec" "$client/lib"
: >"$seen"

for tool in pg_dump pg_dumpall pg_restore psql; do
  cp "/usr/lib/postgresql/$PG_MAJOR/bin/$tool" "$client/libexec/$tool"
  ldd "/usr/lib/postgresql/$PG_MAJOR/bin/$tool" |
    sed -n 's|.*=> \(/[^ ]*\) .*|\1|p' >>"$seen"
  # LD_LIBRARY_PATH on the wrapper, never on the pod: the copied libssl and
  # libpq must not leak into Jellyfin's own process.
  cat >"$client/bin/$tool" <<WRAPPER
#!/bin/sh
LD_LIBRARY_PATH=/usr/lib/postgresql/$PG_MAJOR/lib exec /usr/lib/postgresql/$PG_MAJOR/libexec/$tool "\$@"
WRAPPER
  chmod 0755 "$client/bin/$tool"
done

# Every shared library the tools link, except glibc's core, which the Jellyfin
# image already has at the same version (both are trixie).
sort -u "$seen" |
  grep -vE '/(libc|libm|libdl|libpthread|librt)\.so' |
  while read -r lib; do cp -L "$lib" "$client/lib/"; done
rm -f "$seen"

LD_LIBRARY_PATH="$client/lib" "$client/libexec/pg_dump" --version

# ---------------------------------------------------------------------------
# 2. Connection string
# ---------------------------------------------------------------------------
on_postgres=false
if grep -q 'PLUGIN_PROVIDER' "$DATABASE_XML" 2>/dev/null; then
  on_postgres=true
fi

# The Secret is an OPTIONAL envFrom on purpose (see helmrelease.yaml): while
# this server is still on SQLite, a credential that has not rendered yet must
# not keep production Jellyfin from starting. Once the server IS on PostgreSQL
# the same absence is fatal here instead -- starting with a password that may
# have been rotated away would fail later and less legibly.
if [ -z "${POSTGRES_CONNECTION_STRING:-}" ]; then
  if [ "$on_postgres" = true ]; then
    echo "database.xml names the plugin provider but POSTGRES_CONNECTION_STRING is unset -- see externalsecret.yaml" >&2
    exit 1
  fi
  echo "no POSTGRES_CONNECTION_STRING and database.xml is not on the plugin provider -- SQLite, nothing to sync"
  exit 0
fi

# Only an element that already exists is replaced.
sync_connection_string() {
  [ -f "$1" ] || return 0
  grep -q '<ConnectionString>' "$1" || return 0
  perl -0777 -i -pe '
    my $c = $ENV{POSTGRES_CONNECTION_STRING};
    $c =~ s/&/&amp;/g; $c =~ s/</&lt;/g; $c =~ s/>/&gt;/g;
    s{<ConnectionString>.*?</ConnectionString>}{<ConnectionString>$c</ConnectionString>}s;
  ' "$1"
  echo "connection string synced: $1"
}

if [ "$on_postgres" = true ]; then
  sync_connection_string "$DATABASE_XML"
else
  echo "database.xml is not on the plugin provider yet -- SQLite, left alone"
fi
sync_connection_string "$PLUGIN_XML"
