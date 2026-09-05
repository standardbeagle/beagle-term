#!/bin/bash
# Start backend dev server from bash/WSL
# Usage: ./scripts/start-backend.sh [PORT]

PORT="${1:-5280}"

# PSHOME is deliberately NOT exported here: the GUI sets it to its own AppContext.BaseDirectory
# unconditionally (Program.cs) so dev and the published app load the same PowerShell SDK.
export TEMP="${TEMP:-${LOCALAPPDATA:-$HOME/.local}/Temp}"
export TMP="${TMP:-${LOCALAPPDATA:-$HOME/.local}/Temp}"

exec dotnet run --project src/BeagleTerm/BeagleTerm.csproj \
  -p:SkipFrontend=true -- --dev-server --port "$PORT"
