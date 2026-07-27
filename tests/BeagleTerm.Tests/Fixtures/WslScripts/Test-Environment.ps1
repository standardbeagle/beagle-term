# Test-Environment.ps1
# Verifies working directory tracking and environment variable access.
# All assertions use cross-platform paths and env vars.

# Capture initial location
$initial = (Get-Location).Path
Write-Output "CWD:initial:$initial"

# Navigate to temp directory (exists on both Linux and Windows)
$tempDir = [System.IO.Path]::GetTempPath().TrimEnd([System.IO.Path]::DirectorySeparatorChar)
Set-Location $tempDir
$after = (Get-Location).Path
Write-Output "CWD:after-cd:$after"

# Return to original location
Set-Location $initial
Write-Output "CWD:restored:$((Get-Location).Path)"

# Environment variables that exist on both platforms
Write-Output "ENV:PATH-exists:$(-not [string]::IsNullOrEmpty($env:PATH))"
$homeDir = if ($env:HOME) { $env:HOME } else { $env:USERPROFILE }
Write-Output "ENV:HOME-exists:$(-not [string]::IsNullOrEmpty($homeDir))"

# PowerShell version info -- always available
Write-Output "PS:version:$($PSVersionTable.PSVersion.Major)"
Write-Output "PS:edition:$($PSVersionTable.PSEdition)"

# Platform detection
Write-Output "OS:is-windows:$($IsWindows -eq $true)"
Write-Output "OS:is-linux:$($IsLinux -eq $true)"
Write-Output "OS:is-macos:$($IsMacOS -eq $true)"
