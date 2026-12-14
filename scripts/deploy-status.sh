#!/usr/bin/env bash
# Write the deploy status file a BeagleTerm window reads (docs/features/build-status.md): what is merged but not
# deployed to a machine yet, why each change waits (its CI run), and what the deployed build added.
#
#   scripts/deploy-status.sh --deployed <sha>                    # print the JSON
#   scripts/deploy-status.sh --deployed <sha> --out FILE         # write it (atomically)
#   scripts/deploy-status.sh --push-win <wsl-alias>              # read the installed build on a Windows machine
#                                                                # (as push-windows.sh reaches it) and write the file
#                                                                # into its %USERPROFILE%\.config\beagleterm
#
# Options:
#   --repo OWNER/NAME     the GitHub repository (default: gh's for this checkout)
#   --branch NAME         what deploys come from (default: main)
#   --deployed SHA        the commit deployed on the machine (--push-win reads it from the installed BeagleTerm.exe)
#   --previous SHA        the commit deployed before it, for "new in this build" (--push-win reads it from the
#                         machine's last status file when the deployed commit changed)
#   --ci-workflow NAME    the CI a deploy waits for (default: ".NET Tests", BEAGLE_DEPLOY_CI_WORKFLOW)
#   --ci-label TEXT       its name in the window (default: "Windows CI", BEAGLE_DEPLOY_CI_LABEL)
#   --source TEXT         who wrote the status (default: "github:<repo>")
#
# Run it on a schedule (every few minutes) as well as after each deploy: a deploy that is stuck behind CI runs no
# deploy step, and the point of the file is to say so. Needs gh (authenticated) and jq. Writes nothing else; reads
# only the repository's PRs and workflow runs.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
repo="" branch="main" deployed="" previous="" out="" push_host="" source_label=""
ci_workflow="${BEAGLE_DEPLOY_CI_WORKFLOW:-.NET Tests}"
ci_label="${BEAGLE_DEPLOY_CI_LABEL:-Windows CI}"
max_items=50

while [ $# -gt 0 ]; do
    case "$1" in
        --repo) repo="$2"; shift 2 ;;
        --branch) branch="$2"; shift 2 ;;
        --deployed) deployed="$2"; shift 2 ;;
        --previous) previous="$2"; shift 2 ;;
        --out) out="$2"; shift 2 ;;
        --push-win) push_host="$2"; shift 2 ;;
        --ci-workflow) ci_workflow="$2"; shift 2 ;;
        --ci-label) ci_label="$2"; shift 2 ;;
        --source) source_label="$2"; shift 2 ;;
        -h|--help) sed -n '2,24p' "$0"; exit 0 ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

command -v gh >/dev/null || { echo "ERROR: gh is required" >&2; exit 1; }
command -v jq >/dev/null || { echo "ERROR: jq is required" >&2; exit 1; }
[ -n "$repo" ] || repo=$(cd "$REPO_ROOT" && gh repo view --json nameWithOwner --jq .nameWithOwner)
[ -n "$source_label" ] || source_label="github:$repo"

# ---- the Windows machine, reached as push-windows.sh reaches it (WSL interop) ----
interop='for s in $(ls -t /run/WSL/*_interop 2>/dev/null); do export WSL_INTEROP=$s; /mnt/c/Windows/System32/cmd.exe /c ver >/dev/null 2>&1 && break; done; PS=/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe'
win_status=""
if [ -n "$push_host" ]; then
    profile=$(ssh -o BatchMode=yes "$push_host" "$interop; wslpath -u \"\$(\$PS -NoProfile -Command '\$env:USERPROFILE' | tr -d '\r')\"")
    case "$profile" in /mnt/*) ;; *) echo "ERROR: could not reach Windows on $push_host (got '$profile')" >&2; exit 1 ;; esac
    win_status="$profile/.config/beagleterm/deploy-status.json"
    if [ -z "$deployed" ]; then
        # The installed app's product version is its informational version: <version>+<commit>.
        product=$(ssh -o BatchMode=yes "$push_host" "$interop; \$PS -NoProfile -Command \"(Get-Item \\\"\\\$env:USERPROFILE\\.local\\opt\\beagle-term\\BeagleTerm.exe\\\").VersionInfo.ProductVersion\" | tr -d '\r'")
        deployed=$(printf '%s' "$product" | sed -n 's/.*+\([0-9a-fA-F]\{7,40\}\).*/\1/p' | tr 'A-F' 'a-f')
        [ -n "$deployed" ] || { echo "ERROR: the installed BeagleTerm on $push_host carries no commit (product version '$product')" >&2; exit 1; }
    fi
    if [ -z "$previous" ]; then
        last=$(ssh -o BatchMode=yes "$push_host" "cat '$win_status' 2>/dev/null" || true)
        last_deployed=$(printf '%s' "$last" | jq -r '.deployed.commit // empty' 2>/dev/null || true)
        last_previous=$(printf '%s' "$last" | jq -r '.deployed.previousCommit // empty' 2>/dev/null || true)
        if [ -n "$last_deployed" ] && [ "${last_deployed:0:7}" != "${deployed:0:7}" ]; then previous="$last_deployed"
        else previous="$last_previous"; fi
    fi
fi
[ -n "$deployed" ] || { echo "ERROR: --deployed <sha> (or --push-win <host>) is required" >&2; exit 2; }

# ---- the pull requests a range of commits merged ----
# A merge commit says "Merge pull request #N from …" with the title as its body; a squash merge is "<title> (#N)".
# Commits from inside a merged branch are neither, and are left out: the window lists changes, not commits.
prs_between() { # base head -> JSON array of {number,title,url,commit,mergedAt}, newest first
    gh api "repos/$repo/compare/$1...$2" --jq '.commits' 2>/dev/null | jq --arg repo "$repo" --argjson max "$max_items" '
        [ .[] | . as $c | ($c.commit.message | split("\n")) as $lines
          | ( if ($lines[0] | test("^Merge pull request #[0-9]+")) then
                { number: ($lines[0] | capture("#(?<n>[0-9]+)").n | tonumber),
                  title: ([$lines[1:][] | select(length > 0)][0] // $lines[0]) }
              elif ($lines[0] | test("\\(#[0-9]+\\)$")) then
                { number: ($lines[0] | capture("\\(#(?<n>[0-9]+)\\)$").n | tonumber),
                  title: ($lines[0] | sub(" *\\(#[0-9]+\\)$"; "")) }
              else empty end )
          | . + { url: "https://github.com/\($repo)/pull/\(.number)", commit: $c.sha, mergedAt: $c.commit.committer.date } ]
        | reverse | .[:$max]'
}

head_sha=$(gh api "repos/$repo/commits/$branch" --jq .sha)
pending=$(prs_between "$deployed" "$head_sha" || echo '[]')
[ -n "$pending" ] || pending='[]'
changes='[]'
if [ -n "$previous" ] && [ "${previous:0:7}" != "${deployed:0:7}" ]; then
    changes=$(prs_between "$previous" "$deployed" || echo '[]')
    [ -n "$changes" ] || changes='[]'
fi

# ---- why each waits: its CI run ----
queued=$(gh run list -R "$repo" --workflow "$ci_workflow" --status queued -L 200 --json databaseId --jq length 2>/dev/null || echo 0)
with_state='[]'
while IFS= read -r item; do
    [ -n "$item" ] || continue
    sha=$(printf '%s' "$item" | jq -r .commit)
    run=$(gh run list -R "$repo" --workflow "$ci_workflow" --commit "$sha" -L 1 --json status,conclusion --jq '.[0] // {}' 2>/dev/null || echo '{}')
    state_reason=$(printf '%s' "$run" | jq -c --arg label "$ci_label" --arg queued "$queued" '
        if .status == null then {state: "waiting", reason: "No \($label) run for this merge yet"}
        elif .status == "completed" then
          (if .conclusion == "success" then {state: "ready", reason: "\($label) passed — waiting for the next deploy"}
           elif .conclusion == "cancelled" or .conclusion == "skipped" then {state: "waiting", reason: "\($label) run was \(.conclusion) — waiting for a later run"}
           else {state: "ci-failed", reason: "\($label) failed — will not deploy until fixed"} end)
        elif .status == "in_progress" then {state: "ci-running", reason: "\($label) running"}
        else {state: "waiting-ci", reason: "Waiting for \($label) (\($queued) queued)"} end')
    with_state=$(jq -c --argjson a "$with_state" --argjson i "$item" --argjson s "$state_reason" -n '$a + [$i + $s]')
done < <(printf '%s' "$pending" | jq -c '.[]')

summary=""
count=$(printf '%s' "$with_state" | jq length)
if [ "$count" -gt 0 ]; then
    blocked=$(printf '%s' "$with_state" | jq '[.[] | select(.state == "waiting-ci" or .state == "ci-running")] | length')
    summary="$count change(s) merged since the deployed build"
    [ "$blocked" -gt 0 ] && summary="$summary; $blocked waiting for $ci_label ($queued queued)"
fi

now=$(date -u +%Y-%m-%dT%H:%M:%SZ)
json=$(jq -n --arg source "$source_label" --arg now "$now" --arg deployed "$deployed" --arg previous "$previous" \
    --arg summary "$summary" --argjson changes "$changes" --argjson pending "$with_state" '{
    version: 1,
    source: $source,
    updatedAt: $now,
    summary: (if $summary == "" then null else $summary end),
    deployed: { commit: $deployed, previousCommit: (if $previous == "" then null else $previous end), changes: $changes },
    pending: $pending
}')

if [ -n "$push_host" ]; then
    dir=$(dirname "$win_status")
    printf '%s\n' "$json" | ssh -o BatchMode=yes "$push_host" "mkdir -p '$dir' && cat > '$win_status.tmp' && mv -f '$win_status.tmp' '$win_status'"
    echo "wrote $push_host:$win_status ($count waiting, deployed ${deployed:0:7})" >&2
elif [ -n "$out" ]; then
    mkdir -p "$(dirname "$out")"
    printf '%s\n' "$json" > "$out.tmp" && mv -f "$out.tmp" "$out"
else
    printf '%s\n' "$json"
fi
