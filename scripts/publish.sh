#!/bin/sh
set -eu
cd "$(dirname "$0")/.."
rid=${1:-linux-x64}
dotnet publish src/Recall/Recall.csproj -c Release -r "$rid" -o "artifacts/$rid"
