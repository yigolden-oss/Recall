#!/bin/sh
set -eu
cd "$(dirname "$0")/.."
rid=${1:-linux-x64}
case "$rid" in *[!a-zA-Z0-9.-]*|.|..) echo "Invalid runtime identifier" >&2; exit 1 ;; esac
dotnet publish src/Recall/Recall.csproj -c Release -r "$rid" -o "artifacts/$rid"
rm -rf "artifacts/$rid/web"
