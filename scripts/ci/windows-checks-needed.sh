#!/usr/bin/env bash
# Do the slow jobs (dotnet-tests.yml `test` and `test (linux integration)`, e2e.yml `smoke`) run on this pull request? Prints
# `windows=true|false` and `reason=...` (GITHUB_OUTPUT lines).
#
# Not on a pull request of this repository: they run once for a whole merge batch (merge-batch.yml), on the commit that main then
# becomes. The Windows runners are the scarce part of CI, and one run for each pull request, again for each push to it, held
# them for 11 hours a day. To run them on a branch before that:
#   gh workflow run dotnet-tests.yml --ref <branch>
# A pull request from a fork is never in a batch (its code never reaches a self-hosted runner), so it runs them itself, on
# GitHub-hosted machines.
#
# The workflows check this file out from the BASE branch, so a pull request cannot change the answer for itself.
#
# Usage: [FORK=true] windows-checks-needed.sh <owner/repo> <pr-number>
set -uo pipefail
if [ "${FORK:-}" = true ]; then
  printf 'windows=true\nreason=pull request from a fork: GitHub-hosted machines\n'
else
  printf 'windows=false\nreason=these run on the merge batch, once for all its pull requests\n'
fi
