# Where each Playwright spec runs: the spec's own first line, "// e2e: linux", "// e2e: windows: <why>" or
# "// e2e: linux and windows: <why>", read here for the runners (run-e2e.ps1, run-e2e-linux.ps1). Dot-sourced.
# The lines are checked by tests/playwright/scripts/check-e2e-platforms.mjs (Fast Checks), and dev-setup's bt-e2e reads the same lines to
# send each tier to its machines.
#
# `linux` specs run per change on the Linux fleet runners; `windows` specs need WSL, ConPTY, a win32 branch or the
# local Windows shell and run on the Windows E2E boxes. `linux and windows` specs take another way on Windows (a .cmd
# program, bctl.exe): they run per change on Linux, and in the nightly full suite on both.

# Spec file name -> what its first line says.
function Read-E2ePlatforms([string]$PlaywrightDir) {
    $platforms = @{}
    foreach ($f in Get-ChildItem (Join-Path $PlaywrightDir 'tests') -Filter '*.spec.ts') {
        if ("$(Get-Content $f.FullName -TotalCount 1)" -match '^// e2e: (.*)$') { $platforms[$f.Name] = $Matches[1].Trim() }
    }
    $platforms
}

# Whether a spec runs on `linux` or `windows`. One that does not say is on Windows: that box can run everything, so an
# unclassified spec is never silently dropped.
function Test-E2eTier($Platforms, [string]$Spec, [string]$Tier) {
    $said = "$($Platforms[$Spec])"
    $both = $said -match '^linux and windows: '
    if ($Tier -eq 'linux') { $both -or $said -eq 'linux' } else { $both -or $said -ne 'linux' }
}

# The spec file names BEAGLE_E2E_SPECS's comma-separated patterns select ('dock*', 'split-panes',
# 'pty.spec.ts'), as run-e2e.ps1 and build-e2e.ps1 read them; all of them when it is empty.
function Select-E2eSpecs([string[]]$All, [string]$Patterns) {
    if (-not $Patterns) { return @($All) }
    $p = @($Patterns -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    @($All | Where-Object { $name = $_; @($p | Where-Object { $name -like $_ -or $name -like "$_.spec.ts" }).Count -gt 0 })
}

# Whether a spec drives the Docker fixtures (the SSH auth matrix, the Docker PTY container): the
# runner sets them up only when one does.
function Test-E2eUsesFixtures([string]$SpecPath) {
    (Get-Content $SpecPath -Raw -ErrorAction SilentlyContinue) -match
        'checkSshFixture|checkDockerFixture|checkNoDotnetFixture|checkWorkspaceServer|setupSshWorkspaceSession|setupDockerSession|gotoWorkspaceApp|gotoDockerApp|startSshTarpit|beagle-test-ssh|workspace://|docker://|ssh://'
}

# The failed tests in a playwright JSON report: file, title, duration and first line of the error.
function Get-E2eFailures($Report) {
    $walk = {
        param($Suite, [string]$File)
        if ($null -eq $Suite) { return }
        $f = if ($Suite.file) { $Suite.file } else { $File }
        foreach ($spec in @($Suite.specs | Where-Object { $null -ne $_ })) {
            if ($spec.ok) { continue }
            $r = @($spec.tests | ForEach-Object { $_.results } | Where-Object { $_ }) | Select-Object -Last 1
            [pscustomobject]@{ file = $f; title = $spec.title; durationMs = [int]$r.duration
                               error = if ($r.error.message) { ($r.error.message -replace "`e\[[0-9;]*m", '' -split "`n")[0] } else { $null } }
        }
        foreach ($c in @($Suite.suites | Where-Object { $null -ne $_ })) { & $walk $c $f }
    }
    foreach ($s in @($Report.suites | Where-Object { $null -ne $_ })) { & $walk $s $null }
}

# Seconds each spec file's tests took in a playwright JSON report, as { 'dock.spec.ts': 41 }.
function Get-E2eSpecSeconds($Report) {
    $sum = [ordered]@{}
    $walk = {
        param($Suite, [string]$File)
        $f = if ($Suite.file) { Split-Path $Suite.file -Leaf } else { $File }
        foreach ($r in @($Suite.specs | ForEach-Object { $_.tests } | ForEach-Object { $_.results } | Where-Object { $_ })) { $sum[$f] = [double]$sum[$f] + $r.duration / 1000 }
        foreach ($c in @($Suite.suites | Where-Object { $null -ne $_ })) { & $walk $c $f }
    }
    foreach ($s in @($Report.suites | Where-Object { $null -ne $_ })) { & $walk $s $null }
    foreach ($k in @($sum.Keys)) { $sum[$k] = [math]::Round($sum[$k]) }
    $sum
}

# Keeps a failing batch's playwright output (page snapshots, traces) as <runDir>/batch-<n>-artifacts, and bounds what
# that adds up to: a trace is some megabytes, and nothing else ever removes one. A run keeps traces up to $TracesMB, then
# only the snapshots; the $KeepRuns newest runs that kept anything keep it. The journal of an older run (run.json,
# batches.jsonl, its reports) stays. Returns lines to print: a trace left out, or a run's files removed, is said.
function Save-E2eArtifacts([string]$From, [string]$RunDir, [int]$Batch, [int]$KeepRuns = 10, [int]$TracesMB = 1024) {
    if (-not (Test-Path -LiteralPath $From)) { return }
    $to = Join-Path $RunDir "batch-$Batch-artifacts"
    $traceBytes = { param($Dir) [long](Get-ChildItem -LiteralPath $Dir -Recurse -File -Filter 'trace.zip' -ErrorAction SilentlyContinue |
        Measure-Object Length -Sum).Sum }
    $before = & $traceBytes $RunDir
    $here = & $traceBytes $From
    $withTraces = ($before + $here) -le ($TracesMB * 1MB)
    if ($withTraces) { Copy-Item -LiteralPath $From $to -Recurse -Force -ErrorAction Stop }
    else {
        Copy-Item -LiteralPath $From $to -Recurse -Force -Exclude 'trace.zip' -ErrorAction Stop
        "batch ${Batch}: its $([math]::Round($here / 1MB)) MB of traces are not kept, this run already holds $([math]::Round($before / 1MB)) of $TracesMB MB"
    }
    # Only what a run made: a dated folder with a journal in it, and never through a link.
    $runs = @(Get-ChildItem -LiteralPath (Split-Path $RunDir) -Directory -Attributes !ReparsePoint |
        Where-Object { $_.Name -match '^\d{8}-\d{6}$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'run.json')) } |
        Sort-Object Name -Descending |
        Where-Object { Get-ChildItem -LiteralPath $_.FullName -Directory -Attributes !ReparsePoint -Filter 'batch-*-artifacts' })
    foreach ($old in $runs | Select-Object -Skip $KeepRuns) {
        if ($old.FullName -eq (Get-Item -LiteralPath $RunDir).FullName) { continue }
        Get-ChildItem -LiteralPath $old.FullName -Directory -Attributes !ReparsePoint -Filter 'batch-*-artifacts' | Remove-Item -Recurse -Force -ErrorAction Stop
        "removed the traces and snapshots of run $($old.Name); its journal stays"
    }
}
