# Build what the Playwright E2E suite runs, and nothing else.
#
#   tman build-e2e                       # what BEAGLE_E2E_SPECS selects (unset: the whole suite)
#   pwsh scripts/build-e2e.ps1 -Frontend always|never|auto
#
# `tman build` builds BeagleTerm.sln: the test project, the SDK and a production frontend bundle
# included. E2E needs none of those for almost every spec. What it runs is:
#   * the backend (src/BeagleTerm), which run-e2e.ps1 starts with `dotnet run`. Its build also
#     builds the local SessionServer, the PtyHost beside it, and publishes the linux-x64 SC/FD
#     payloads the WSL/SSH specs deploy (BeagleTerm.csproj: BuildLocalSessionServer,
#     PublishSessionServer);
#   * for the specs that start the optional web host add-on themselves and serve the production
#     frontend bundle through it (they name `BeagleTerm/wwwroot`: web-pairing, mobile-held-consent),
#     src/BeagleTerm.Web, which references the backend so one build covers both, and the bundle in
#     src/BeagleTerm/wwwroot. Every other spec runs against Vite's dev server and no web host.
#     -Frontend auto builds them when the selected specs include such a spec; matching on the spec's
#     text means a new one is covered by default.
#
# Measured on the Windows E2E boxes (dev-setup bt-e2e journals, 2026-12-07..12): the solution build
# was 41% of box time, a median 4.7 min of a 9.5 min targeted run.
#
# The build runs SkipFrontend=true whenever the bundle is not needed, which is the same set of
# outputs `start-backend.ps1` builds and runs (-p:SkipFrontend=true), so run-e2e.ps1 can start
# this build as it is (BEAGLE_E2E_PREBUILT=1: no build on the first backend start).

param(
    # The web host and the production frontend bundle: auto = when a selected spec reads them.
    [ValidateSet('auto', 'always', 'never')][string]$Frontend = 'auto'
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Set-Location $repo

# The spec files this build is for: BEAGLE_E2E_SPECS's patterns (run-e2e.ps1 reads the same
# variable the same way), else all of them.
function Get-SelectedSpecs {
    $all = @(Get-ChildItem (Join-Path $repo 'tests/playwright/tests') -Filter '*.spec.ts' | Sort-Object Name)
    if (-not $env:BEAGLE_E2E_SPECS) { return $all }
    $patterns = @($env:BEAGLE_E2E_SPECS -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    @($all | Where-Object { $name = $_.Name; @($patterns | Where-Object { $name -like $_ -or $name -like "$_.spec.ts" }).Count -gt 0 })
}

$bundle = switch ($Frontend) {
    'always' { $true }
    'never' { $false }
    default {
        $readers = @(Get-SelectedSpecs | Where-Object { (Get-Content $_.FullName -Raw) -match 'BeagleTerm/wwwroot' })
        if ($readers) { Write-Host "[build-e2e] web host + production frontend bundle: $(($readers | ForEach-Object Name) -join ', ') read them" }
        [bool]$readers
    }
}

$started = Get-Date
$buildArgs = if ($bundle) { @('build', 'src/BeagleTerm.Web/BeagleTerm.Web.csproj', '--nologo') }
             else { @('build', 'src/BeagleTerm/BeagleTerm.csproj', '--nologo', '-p:SkipFrontend=true') }
Write-Host "[build-e2e] dotnet $($buildArgs -join ' ')"
& dotnet @buildArgs
$code = $LASTEXITCODE
Write-Host ("[build-e2e] {0} in {1:n1} min" -f $(if ($code -eq 0) { 'built' } else { "FAILED (exit $code)" }), ((Get-Date) - $started).TotalMinutes)
exit $code
