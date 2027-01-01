#!/bin/sh
# Builds prfl and its tests. Start it with run.sh.
set -eu
if ! command -v dotnet >/dev/null; then
  echo "Install the .NET 10 SDK first: https://dotnet.microsoft.com/download" >&2
  exit 1
fi
exec dotnet build "$(dirname "$0")/Prfl.slnx"
