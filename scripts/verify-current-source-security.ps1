[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$verificationRoot = Join-Path ([System.IO.Path]::GetTempPath()) (
    'beagle-term-security-' + [guid]::NewGuid().ToString('N'))
$packagesRoot = Join-Path $verificationRoot 'packages'
$solution = Join-Path $repoRoot 'BeagleTerm.sln'
$testProject = Join-Path $repoRoot 'tests/BeagleTerm.Tests/BeagleTerm.Tests.csproj'
$testFilter = @(
    'FullyQualifiedName~GitRpcHandlerTests'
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

    Push-Location $repoRoot
    try {
        dotnet restore $solution --locked-mode --disable-build-servers `
            "-p:IsolatedBuildRoot=$verificationRoot"
        if ($LASTEXITCODE -ne 0) { throw "Locked restore failed with exit code $LASTEXITCODE." }

        dotnet test $testProject --no-restore --disable-build-servers `
            "-p:IsolatedBuildRoot=$verificationRoot" `
            '-p:RestorePackagesWithLockFile=false' `
            --filter $testFilter
        if ($LASTEXITCODE -ne 0) { throw "Security verification failed with exit code $LASTEXITCODE." }
    }
    finally {
        Pop-Location
        $env:NUGET_PACKAGES = $previousPackagesRoot
    }
}
finally {
    # Some project-reference build targets evaluate runtime-specific graphs and
    # rewrite lock files even with --no-restore. Verification must be read-only.
    foreach ($entry in $lockSnapshots.GetEnumerator()) {
        [System.IO.File]::WriteAllBytes($entry.Key, $entry.Value)
    }
    if (Test-Path -LiteralPath $verificationRoot) {
        Remove-Item -LiteralPath $verificationRoot -Recurse -Force
    }
}
