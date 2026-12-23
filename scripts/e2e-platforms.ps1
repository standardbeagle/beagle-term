# Where each Playwright spec runs: the spec's own first line, "// e2e: linux" or "// e2e: windows: <why>", read
# here for the runners (run-e2e.ps1, run-e2e-linux.ps1). Dot-sourced. The lines are checked by
# tests/playwright/scripts/check-e2e-platforms.mjs (Fast Checks), and dev-setup's bt-e2e reads the same lines to
# send each tier to its machines.
#
# `linux` specs run per change on the Linux fleet runners; `windows` specs need WSL, ConPTY, a win32 branch or the
# local Windows shell and run on the Windows E2E boxes. The Windows boxes can run every spec, and the nightly full
# suite there does.

# Spec file name -> what its first line says.
function Read-E2ePlatforms([string]$PlaywrightDir) {
    $platforms = @{}
    foreach ($f in Get-ChildItem (Join-Path $PlaywrightDir 'tests') -Filter '*.spec.ts') {
        if ("$(Get-Content $f.FullName -TotalCount 1)" -match '^// e2e: (.*)$') { $platforms[$f.Name] = $Matches[1].Trim() }
    }
    $platforms
}

# `linux` or `windows`. A spec that does not say is `windows`: that box runs everything, so an unclassified spec is
# never silently dropped.
function Get-E2eTier($Platforms, [string]$Spec) {
    if ($Platforms[$Spec] -eq 'linux') { 'linux' } else { 'windows' }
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
