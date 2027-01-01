#!/bin/sh
# Starts prfl as it was last built with build.sh. Add the path of a recording to open it.
set -eu
app="$(dirname "$0")/src/Prfl.App"
if [ ! -f "$app/bin/Debug/net10.0/prfl" ]; then
  echo "prfl hasn't been built yet. Run build.sh first." >&2
  exit 1
fi
exec dotnet run --no-build --project "$app" -- "$@"
