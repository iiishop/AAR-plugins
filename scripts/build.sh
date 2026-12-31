#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
for plugin in plugins/harness-daemon samples/synthetic-harness-{alpha,beta}; do
  out="dist/${plugin##*/}"
  dotnet publish "$plugin" -c Release -o "$out" -p:DebugType=None
  test -f "$out/aar-plugin.json"
  test ! -f "$out/Aar.PluginSdk.dll"
  test ! -f "$out/Aar.Contracts.dll"
done
