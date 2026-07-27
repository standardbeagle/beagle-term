#!/usr/bin/env bash
# Returns "true" if the Docker fixture is running, "false" otherwise.
# On Windows, checks via WSL since Docker runs there.

if [[ "$(uname -s)" == MINGW* || "$(uname -s)" == MSYS* || "$(uname -o 2>/dev/null)" == "Msys" ]]; then
    wsl docker inspect beagleterm-docker-fixture --format '{{.State.Running}}' 2>/dev/null || echo "false"
else
    docker inspect beagleterm-docker-fixture --format '{{.State.Running}}' 2>/dev/null || echo "false"
fi
