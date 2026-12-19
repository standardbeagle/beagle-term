#!/usr/bin/env bash
# Deploys the real session-server payload to stock distribution containers with the scripts an SSH
# connect runs (InstallerContainerTests). Needs Docker. From the repository root, on a build host:
#   bash scripts/test-installer-containers.sh
set -euo pipefail
cd "$(dirname "$0")/.."
bash scripts/build-session-server-payloads.sh
BEAGLE_TEST_PAYLOAD="$PWD/publish/session-server/linux-x64" \
    dotnet test tests/BeagleTerm.Tests/BeagleTerm.Tests.csproj -m:"${FLEET_RUN_CORES:-2}" \
    --filter "FullyQualifiedName~InstallerContainerTests" --logger "console;verbosity=detailed"
