#!/bin/sh
# Self-hosted runner guard: refuse any job whose code comes from a fork.
# The Linux twin of job-started.ps1 — read that file's header for why it exists.
#
# Install on every Linux self-hosted runner (buildhost3-1, buildhost3-2, wsl-linux-org): copy it OUT of
# the work tree, chmod +x, add to the runner's `.env` beside `run.sh`, restart the service:
#
#   ACTIONS_RUNNER_HOOK_JOB_STARTED=/opt/sb-runner-hooks/job-started.sh
#   RUNNER_GUARD_ALLOWED_REPOS=standardbeagle/beagle-term,...   (optional)
#
# Needs jq or python3 to read a pull request's payload; with neither, a PR-type job is refused
# (fail closed) and every other job runs.

deny() {
    echo "::error::runner-guard: $1. This self-hosted runner does not run code from forks." >&2
    exit 1
}

repo="${GITHUB_REPOSITORY:-}"
event="${GITHUB_EVENT_NAME:-}"
[ -n "$repo" ] && [ -n "$event" ] || deny "GITHUB_REPOSITORY or GITHUB_EVENT_NAME is not set"

if [ -n "${RUNNER_GUARD_ALLOWED_REPOS:-}" ]; then
    found=no
    old_ifs=$IFS; IFS=,
    for r in $RUNNER_GUARD_ALLOWED_REPOS; do
        r=$(printf '%s' "$r" | tr -d ' ')
        [ "$r" = "$repo" ] && found=yes
    done
    IFS=$old_ifs
    [ "$found" = yes ] || deny "repository $repo is not in RUNNER_GUARD_ALLOWED_REPOS"
fi

case "$event" in
    merge_group) exit 0 ;;   # a merge queue builds commits already on a branch of this repository
    pull_request|pull_request_target|pull_request_review|pull_request_review_comment)
        query_jq='.pull_request.head.repo.full_name // ""'
        query_py='((d.get("pull_request") or {}).get("head") or {}).get("repo") or {}' ;;
    workflow_run)
        query_jq='.workflow_run.head_repository.full_name // ""'
        query_py='(d.get("workflow_run") or {}).get("head_repository") or {}' ;;
    *) exit 0 ;;             # push, tag, workflow_dispatch, schedule: write access only
esac

path="${GITHUB_EVENT_PATH:-}"
[ -n "$path" ] && [ -r "$path" ] || deny "event $event has no readable GITHUB_EVENT_PATH"

if command -v jq >/dev/null 2>&1; then
    head=$(jq -r "$query_jq" "$path" 2>/dev/null) || deny "event payload for $event could not be parsed"
elif command -v python3 >/dev/null 2>&1; then
    head=$(python3 -I -c "import json,sys; d=json.load(open(sys.argv[1])); print(($query_py).get('full_name') or '')" "$path" 2>/dev/null) \
        || deny "event payload for $event could not be parsed"
else
    deny "neither jq nor python3 is installed to read the $event payload"
fi

# A deleted fork leaves head.repo null: unknown is treated as foreign.
[ -n "$head" ] && [ "$head" != "null" ] || deny "$event has no head repository"
[ "$head" = "$repo" ] || deny "$event comes from $head, not $repo"
exit 0
