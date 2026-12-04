# Self-hosted runner guard: refuse any job whose code comes from a fork.
#
# Install on every self-hosted runner (Windows: win-basebox, win-basebox2), in the runner's
# `.env` file beside `run.cmd`, then restart the runner service:
#
#   ACTIONS_RUNNER_HOOK_JOB_STARTED=C:\sb-runner\hooks\job-started.ps1
#
# Copy this file OUT of the work tree first (the runner runs the hook before checkout, and a job
# must never be able to rewrite its own guard). Optional, also in `.env`:
#
#   RUNNER_GUARD_ALLOWED_REPOS=standardbeagle/beagle-term,standardbeagle/other-private-repo
#
# Why this exists and the workflow `if:`s are not enough: for a `pull_request` event GitHub runs
# the workflow files FROM THE PULL REQUEST. A fork can edit `runs-on:` back to `self-hosted` and
# delete every `if:`. The workflows route fork PRs to GitHub-hosted runners so that honest PRs
# work; this hook is what stops a dishonest one, because it lives on the machine, not in the repo.
# A non-zero exit fails the job before any step runs.
#
# Works on Windows PowerShell 5.1 and PowerShell 7. scripts/ci/runner-guard/test.ps1 covers it.

$ErrorActionPreference = 'Stop'

function Deny([string]$why) {
    [Console]::Error.WriteLine("::error::runner-guard: $why. This self-hosted runner does not run code from forks.")
    exit 1
}

$repo = $env:GITHUB_REPOSITORY
$eventName = $env:GITHUB_EVENT_NAME
if ([string]::IsNullOrEmpty($repo) -or [string]::IsNullOrEmpty($eventName)) {
    Deny 'GITHUB_REPOSITORY or GITHUB_EVENT_NAME is not set'
}

$allowed = $env:RUNNER_GUARD_ALLOWED_REPOS
if (-not [string]::IsNullOrEmpty($allowed)) {
    $list = $allowed.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ }
    if ($list -notcontains $repo) { Deny "repository $repo is not in RUNNER_GUARD_ALLOWED_REPOS" }
}

# Events whose code or inputs can come from a pull request's head.
$prEvents = @('pull_request', 'pull_request_target', 'pull_request_review', 'pull_request_review_comment', 'merge_group')
if ($prEvents -notcontains $eventName -and $eventName -ne 'workflow_run') {
    exit 0   # push, tag, workflow_dispatch, schedule: only someone with write access can cause these
}

$path = $env:GITHUB_EVENT_PATH
if ([string]::IsNullOrEmpty($path) -or -not (Test-Path -LiteralPath $path)) {
    Deny "event $eventName has no readable GITHUB_EVENT_PATH"
}
try {
    $payload = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
} catch {
    Deny "event payload for $eventName could not be parsed"
}

$head = $null
if ($eventName -eq 'merge_group') {
    exit 0   # a merge queue builds commits already on a branch of this repository
} elseif ($eventName -eq 'workflow_run') {
    if ($payload.workflow_run -and $payload.workflow_run.head_repository) {
        $head = $payload.workflow_run.head_repository.full_name
    }
} else {
    if ($payload.pull_request -and $payload.pull_request.head -and $payload.pull_request.head.repo) {
        $head = $payload.pull_request.head.repo.full_name
    }
}

# A deleted fork leaves head.repo null: unknown is treated as foreign.
if ([string]::IsNullOrEmpty($head)) { Deny "$eventName has no head repository" }
if ($head -ne $repo) { Deny "$eventName comes from $head, not $repo" }
exit 0
