#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SESSION_SERVER="$REPO_ROOT/src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj"
# Target the Debug dev-server output dir that 'dotnet run' uses
TARGET="$REPO_ROOT/src/BeagleTerm/bin/Debug/net10.0/session-server/linux-x64"

echo "==> Publishing session server (linux-x64, self-contained) -> $TARGET"
dotnet publish "$SESSION_SERVER" \
    -c Debug \
    -r linux-x64 \
    -p:SelfContained=true \
    -o "$TARGET"

echo ""
echo "Session server deployed to: $TARGET"
echo "Restart the backend for it to take effect, then run WSL workspace tests."
