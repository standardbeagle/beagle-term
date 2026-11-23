# Run a command with the Docker test fixtures up for exactly as long as it runs.
#
#   scripts/with-fixtures.ps1 <ssh|docker|all> <command> [args...]
#   scripts/with-fixtures.ps1 <ssh|docker|all>            # hold them until this is stopped
#
# Prefer through tman, which is what labels the containers with a run id it will reap:
#   tman integration           # the SSH integration tier (Category=SshIntegration) on fresh fixtures
#   tman fixtures              # hold all fixtures for interactive work; `tman kill fixtures` ends it
#
# The fixtures are created for this run (tman.run=$TMAN_RUN_ID) and removed in `finally`, whether
# the command passed, failed or was interrupted; if this process is killed outright, tman removes
# them once the run is no longer live. They are never left for a later run to reuse: long-lived
# fixtures each ran a SessionServer daemon and were found piling up hours after their runs.
#
# No param() block, for the reason run-tests.ps1 gives: the forwarded command carries `--flags`.

. (Join-Path $PSScriptRoot 'docker-fixtures.ps1')

if ($args.Count -lt 1 -or $args[0] -notin @('ssh', 'docker', 'all')) {
    Write-Error 'usage: with-fixtures.ps1 <ssh|docker|all> [command args...]'
    exit 2
}
$fixtures = if ($args[0] -eq 'all') { @('ssh', 'docker') } else { @([string]$args[0]) }
$command = @($args | Select-Object -Skip 1)

Enable-TmanRunIdInWsl
& wsl.exe docker info *> $null
if ($LASTEXITCODE -ne 0) {
    Write-Host '[fixtures] Docker is not available in the default WSL distro; the fixture tests will skip' -ForegroundColor Yellow
    $fixtures = @()
}

$exit = 0   # with no fixture to set up (no Docker) the command still runs, its tests skipping
try {
    if ($fixtures.Count -gt 0) { Start-FixtureKeepAlive }
    foreach ($fixture in $fixtures) {
        Write-Host "[fixtures] setting up $fixture for tman run '$env:TMAN_RUN_ID'" -ForegroundColor Cyan
        $code = Invoke-FixtureScript $fixture 'setup.sh'
        if ($code -ne 0) {
            Write-Host "[fixtures] $fixture setup failed (exit $code)" -ForegroundColor Red
            exit 2   # finally still runs: a half-set-up fixture is removed too
        }
    }
    if ($command.Count -eq 0) {
        Write-Host '[fixtures] fixtures are up; holding them until this run is stopped (tman kill fixtures)' -ForegroundColor Cyan
        while ($true) { Start-Sleep -Seconds 3600 }
    }
    $exe = [string]$command[0]
    $rest = @($command | Select-Object -Skip 1)
    & $exe @rest
    $exit = $LASTEXITCODE
} finally {
    Remove-RunFixtures $fixtures
    Stop-FixtureKeepAlive
}
exit $exit
