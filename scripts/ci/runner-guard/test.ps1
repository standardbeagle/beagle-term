# Exercises job-started.ps1 and (where sh exists) job-started.sh against synthetic event payloads.
#   pwsh scripts/ci/runner-guard/test.ps1
$ErrorActionPreference = 'Stop'
$dir = $PSScriptRoot
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("runner-guard-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
$repo = 'standardbeagle/beagle-term'

function Payload([string]$name, $obj) {
    $p = Join-Path $tmp "$name.json"
    ($obj | ConvertTo-Json -Depth 8) | Set-Content -LiteralPath $p -Encoding utf8
    $p
}

$cases = @(
    @{ n = 'push';               e = 'push';              p = @{};                                                                    ok = $true }
    @{ n = 'dispatch';           e = 'workflow_dispatch'; p = @{};                                                                    ok = $true }
    @{ n = 'same-repo PR';       e = 'pull_request';      p = @{ pull_request = @{ head = @{ repo = @{ full_name = $repo } } } };     ok = $true }
    @{ n = 'fork PR';            e = 'pull_request';      p = @{ pull_request = @{ head = @{ repo = @{ full_name = 'evil/beagle-term' } } } }; ok = $false }
    @{ n = 'deleted-fork PR';    e = 'pull_request';      p = @{ pull_request = @{ head = @{ repo = $null } } };                      ok = $false }
    @{ n = 'fork PR review';     e = 'pull_request_review'; p = @{ pull_request = @{ head = @{ repo = @{ full_name = 'evil/x' } } } }; ok = $false }
    @{ n = 'fork PR target';     e = 'pull_request_target'; p = @{ pull_request = @{ head = @{ repo = @{ full_name = 'evil/x' } } } }; ok = $false }
    @{ n = 'workflow_run fork';  e = 'workflow_run';      p = @{ workflow_run = @{ head_repository = @{ full_name = 'evil/x' } } };  ok = $false }
    @{ n = 'workflow_run same';  e = 'workflow_run';      p = @{ workflow_run = @{ head_repository = @{ full_name = $repo } } };     ok = $true }
    @{ n = 'not allowlisted';    e = 'push';              p = @{}; allow = 'standardbeagle/other';                                   ok = $false }
    @{ n = 'allowlisted';        e = 'push';              p = @{}; allow = "standardbeagle/other, $repo";                            ok = $true }
)

$runners = @(@{ name = 'ps1'; cmd = { param($s) & pwsh -NoProfile -File (Join-Path $dir 'job-started.ps1') 2>$null; $LASTEXITCODE } })
if (Get-Command sh -ErrorAction SilentlyContinue) {
    $runners += @{ name = 'sh'; cmd = { param($s) & sh (Join-Path $dir 'job-started.sh') 2>$null; $LASTEXITCODE } }
}

$fail = 0
foreach ($r in $runners) {
    foreach ($c in $cases) {
        $env:GITHUB_REPOSITORY = $repo
        $env:GITHUB_EVENT_NAME = $c.e
        $env:GITHUB_EVENT_PATH = Payload ($c.n -replace '\W', '-') $c.p
        $env:RUNNER_GUARD_ALLOWED_REPOS = $c.allow
        $code = & $r.cmd $null
        $passed = (($code -eq 0) -eq $c.ok)
        if (-not $passed) { $fail++ }
        '{0,-4} {1,-20} exit {2}  {3}' -f $r.name, $c.n, $code, $(if ($passed) { 'ok' } else { 'WRONG' })
    }
}
Remove-Item -Recurse -Force $tmp
if ($fail) { throw "$fail case(s) wrong" }
'all cases ok'
