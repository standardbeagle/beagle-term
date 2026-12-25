# Docker test fixtures (tests/playwright/fixtures/{ssh,docker}) from PowerShell. Dot-sourced by
# run-e2e.ps1 and with-fixtures.ps1; the lifecycle itself is in tests/playwright/fixtures/lifecycle.sh.
#
# Every fixture container belongs to the test run that created it: it is labelled
# tman.run=$env:TMAN_RUN_ID, its run removes it when it ends, and tman removes it when that run is
# no longer live (a run killed before its own teardown). Docker runs in WSL here, and a Windows
# environment variable does not reach a WSL process unless WSLENV names it, so without
# Enable-TmanRunIdInWsl every container would be labelled with an empty run id that nothing reaps.

$script:FixturesRoot = Join-Path (Split-Path $PSScriptRoot -Parent) 'tests\playwright\fixtures'

# Put TMAN_RUN_ID on WSLENV for this process and everything it starts (playwright's global setup
# and its own wsl calls included). Warns when the run is not under tman at all.
function Enable-TmanRunIdInWsl {
    if (-not $env:TMAN_RUN_ID) {
        Write-Host '[fixtures] TMAN_RUN_ID is not set: this run is not under tman, so if it dies nothing removes its Docker fixtures. Run it through tman.' -ForegroundColor Yellow
    }
    $rest = @("$env:WSLENV" -split ':' | Where-Object { $_ -and ($_ -split '/')[0] -ne 'TMAN_RUN_ID' })
    $env:WSLENV = (@('TMAN_RUN_ID/u') + $rest) -join ':'
}

# The path as WSL spells it. wsl.exe can fail for a moment (its service is busy or starting) and then prints its own message to
# stdout, in UTF-16: put into a command line unread, its NULs cut the line off, and bash says only "unexpected EOF".
function ConvertTo-WslPath([string]$Path) {
    for ($try = 1; ; $try++) {
        $said = ((& wsl.exe wslpath -a ($Path -replace '\\', '/')) -join ' ').Replace([string][char]0, '').Trim()
        if ($LASTEXITCODE -eq 0 -and $said.StartsWith('/')) { return $said }
        if ($try -ge 4) { throw "WSL could not say where $Path is (exit $LASTEXITCODE): $said" }
        Write-Host "[fixtures] WSL did not answer (exit $LASTEXITCODE): $said; asking again in 5 s" -ForegroundColor Yellow
        Start-Sleep -Seconds 5
    }
}

# Runs <fixture>/<script> (ssh|docker, setup.sh|teardown.sh) in WSL; returns its exit code.
# The run id is also exported explicitly in the command: WSLENV is what the playwright children
# rely on, this is what the fixture scripts rely on.
function Invoke-FixtureScript([string]$Fixture, [string]$Script, [string[]]$ScriptArgs = @()) {
    $dir = Join-Path $script:FixturesRoot $Fixture
    try { $wslDir = ConvertTo-WslPath $dir }
    catch { Write-Host "[fixtures] $($_.Exception.Message)" -ForegroundColor Red; return 1 }
    $command = "export TMAN_RUN_ID='$env:TMAN_RUN_ID'; cd '$wslDir' && bash $Script $($ScriptArgs -join ' ')"
    # To the console, not the pipeline: callers read only the exit code.
    & wsl.exe bash -lc $command | Out-Host
    return $LASTEXITCODE
}

# WSL shuts the distro down once no Windows process holds it open, and systemd stops Docker with
# it: every fixture exits (255) a few seconds into whatever runs next, and the tests that probe the
# ports from Windows skip. The fixtures' port forwards do not count as holding it. One idle process
# in the default distro (where `wsl.exe docker` runs) for the life of the run keeps it up.
# run-e2e.ps1 has its own (it also holds the dedicated E2E distro).
function Start-FixtureKeepAlive {
    if (-not ($script:fixtureKeepAlive -and -not $script:fixtureKeepAlive.HasExited)) {
        $script:fixtureKeepAlive = Start-Process wsl.exe -ArgumentList '--', 'sleep', 'infinity' -WindowStyle Hidden -PassThru
    }
}

function Stop-FixtureKeepAlive {
    $p = $script:fixtureKeepAlive
    $script:fixtureKeepAlive = $null
    if ($p -and -not $p.HasExited) { try { $p.Kill() } catch { } }
}

# Removes the fixture containers this run owns. Never throws: it runs from finally blocks.
function Remove-RunFixtures([string[]]$Fixtures = @('ssh', 'docker')) {
    foreach ($fixture in $Fixtures) {
        try { [void](Invoke-FixtureScript $fixture 'teardown.sh') }
        catch { Write-Host "[fixtures] $fixture teardown failed: $($_.Exception.Message)" -ForegroundColor Yellow }
    }
}
