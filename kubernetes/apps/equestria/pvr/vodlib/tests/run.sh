#!/usr/bin/env bash
# Runs vodlib's planning tests: App.cs with its web server swapped for planning.cs (or the file
# given as the first argument). App.cs is one file for the ConfigMap, so this is how its types are
# reached from a test.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
tests=${1:-$here/planning.cs}
build=$(mktemp -d)
trap 'rm -rf "$build"' EXIT

awk -v tests="$tests" '
  /^var builder = WebApplication/ { while ((getline line < tests) > 0) print line; skip = 1 }
  skip && /^\/\/ CONFIGURATION$/ { skip = 0 }
  !skip
' "$here/../resources/App.cs" >"$build/App.cs"

export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=${DOTNET_SYSTEM_GLOBALIZATION_INVARIANT:-1}
cd "$build"
dotnet run App.cs
