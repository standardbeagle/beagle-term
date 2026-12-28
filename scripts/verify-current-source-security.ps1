[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'fleet-cores.ps1')   # Get-FleetMsBuildArgs: -m:N under a fleet booking, else nothing
$verificationRoot = Join-Path ([System.IO.Path]::GetTempPath()) (
    'beagle-term-security-' + [guid]::NewGuid().ToString('N'))
$packagesRoot = Join-Path $verificationRoot 'packages'
$solution = Join-Path $repoRoot 'BeagleTerm.sln'
$testProject = Join-Path $repoRoot 'tests/BeagleTerm.Tests/BeagleTerm.Tests.csproj'
$testFilter = @(
    'FullyQualifiedName~GitRpcHandlerTests'
    'FullyQualifiedName~GitWorktreeRpcTests'
    'FullyQualifiedName~GitProxyTests'
    'FullyQualifiedName~GitServiceTests'
    'FullyQualifiedName~ProcessRunnerSecurityTests'
    # The PowerShell git functions (GitFunctions.ps1) drive the same containment surface from
    # the runspace side. Their namespace (.PowerShell.Git.) is excluded from the fast gate, and
    # until this line they ran under neither the gate nor this script — only under `tman test`.
    'FullyQualifiedName~GitFunctionIntegrationTests'
) -join '|'
$lockSnapshots = @{}
Get-ChildItem -Path $repoRoot -Filter packages.lock.json -File -Recurse | ForEach-Object {
    $lockSnapshots[$_.FullName] = [System.IO.File]::ReadAllBytes($_.FullName)
}

New-Item -ItemType Directory -Path $verificationRoot | Out-Null

try {
    $previousPackagesRoot = $env:NUGET_PACKAGES
    $env:NUGET_PACKAGES = $packagesRoot
    # The tests are built outside the checkout, so one that reads source files is told where it is (Helpers/SourceTree).
    $previousCheckout = $env:BEAGLE_CHECKOUT
    $env:BEAGLE_CHECKOUT = $repoRoot

    Push-Location $repoRoot
    try {
        dotnet restore $solution --locked-mode --disable-build-servers `
            "-p:IsolatedBuildRoot=$verificationRoot"
        if ($LASTEXITCODE -ne 0) { throw "Locked restore failed with exit code $LASTEXITCODE." }

        dotnet test $testProject --no-restore --disable-build-servers @(Get-FleetMsBuildArgs) `
            "-p:IsolatedBuildRoot=$verificationRoot" `
            '-p:RestorePackagesWithLockFile=false' `
            --filter $testFilter
        if ($LASTEXITCODE -ne 0) { throw "Security verification failed with exit code $LASTEXITCODE." }
    }
    finally {
        Pop-Location
        $env:NUGET_PACKAGES = $previousPackagesRoot
        $env:BEAGLE_CHECKOUT = $previousCheckout
    }
}
finally {
    # Some project-reference build targets evaluate runtime-specific graphs and
    # rewrite lock files even with --no-restore. Verification must be read-only.
    foreach ($entry in $lockSnapshots.GetEnumerator()) {
        [System.IO.File]::WriteAllBytes($entry.Key, $entry.Value)
    }
    if (Test-Path -LiteralPath $verificationRoot) {
        # Compiler/build servers outlive the commands above holding the isolated bin/obj
        # directories open; shut them down before deleting. Then absorb the transient hold
        # that outlives them (Defender/indexer scanning the freshly written DLLs releases
        # in well under half a minute) rather than failing the whole run at the broom
        # closet — the verification itself already passed.
        dotnet build-server shutdown | Out-Null
        foreach ($attempt in 1..6) {
            try {
                Remove-Item -LiteralPath $verificationRoot -Recurse -Force -ErrorAction Stop
                break
            }
            catch {
                if ($attempt -eq 6) {
                    # Never throw from here: it would turn a passed verification into exit 1 (seen:
                    # 211 passed, exit 1) or, worse, replace a real failure's exception with this
                    # one. A directory under %TEMP% left behind is a warning, not a verdict.
                    Write-Warning "could not remove $verificationRoot (still in use): $($_.Exception.Message)"
                    break
                }
                Start-Sleep -Seconds 5
            }
        }
    }
}
