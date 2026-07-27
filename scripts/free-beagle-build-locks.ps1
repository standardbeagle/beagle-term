<#
.SYNOPSIS
  Stop running BeagleTerm instances that lock Debug build outputs, so `dotnet build`
  can copy DLLs to bin/.

.DESCRIPTION
  On Windows a live BeagleTerm GUI (`BeagleTerm.exe`) and the persistent local
  SessionServer daemon (`BeagleTerm.SessionServer.dll --local`) hold open handles to
  BeagleTerm.Core.dll / .Capabilities.dll / .Services.dll. A Debug build then fails
  with MSB3021/MSB3027 ("being used by another process") even though compilation
  succeeded. This is a transient-environment blocker for every build gate.

  This script stops those holders. It targets ONLY processes whose command line
  points into THIS repo's build tree (plus stale playwright temp-dir dev-servers),
  so it never touches an unrelated checkout. It does NOT touch the frontend Vite
  dev server (node/esbuild) or the WorkTrack MCP daemon.

  Prefer this over a blanket `taskkill` — it is scoped and idempotent.

.PARAMETER RepoRoot
  Repo whose build outputs must be freed. Defaults to the repo containing this script.

.PARAMETER IncludeStalePlaywright
  Also kill orphaned BeagleTerm dev-servers left in the temp dir by prior E2E runs.

.EXAMPLE
  pwsh scripts/free-beagle-build-locks.ps1
#>
[CmdletBinding()]
param(
  [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),
  [switch]$IncludeStalePlaywright = $true
)

$ErrorActionPreference = 'Stop'
$repoNorm = ($RepoRoot -replace '/', '\').TrimEnd('\')
$killed = @()

$procs = Get-CimInstance Win32_Process | Where-Object {
  $_.CommandLine -and (
    # BeagleTerm processes rooted in this repo's build tree
    ($_.CommandLine -match [regex]::Escape($repoNorm) -and
     $_.CommandLine -match 'BeagleTerm(\.SessionServer)?\.(exe|dll)') -or
    # stale playwright temp-dir dev-servers (orphaned E2E leftovers)
    ($IncludeStalePlaywright -and $_.CommandLine -match 'beagle-term-playwright-\d+.*BeagleTerm\.dll')
  )
} | Where-Object {
  # Never kill the frontend toolchain or the build we might be running right now
  $_.CommandLine -notmatch 'vite|esbuild|node_modules' -and
  $_.CommandLine -notmatch 'dotnet build|MSBuild\.dll'
}

foreach ($p in $procs) {
  try {
    Stop-Process -Id $p.ProcessId -Force -ErrorAction Stop
    $killed += "$($p.ProcessId) ($($p.Name))"
    Write-Output "stopped $($p.ProcessId) $($p.Name): $($p.CommandLine.Substring(0,[Math]::Min(100,$_.CommandLine.Length)))"
  } catch {
    Write-Output "could not stop $($p.ProcessId): $_"
  }
}

if (-not $killed) { Write-Output 'no BeagleTerm build-lock holders found (build outputs are free)' }
else { Start-Sleep -Seconds 2; Write-Output "freed build locks: $($killed -join ', ')" }
