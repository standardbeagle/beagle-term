# Start backend dev server from PowerShell
# Usage: ./scripts/start-backend.ps1 [-Port 5280] [-NoWatch]

param(
    [int]$Port = 5280,
    [switch]$NoWatch
)

$env:PSHOME = (Get-Command pwsh).Source | Split-Path
Write-Host "PSHOME: $env:PSHOME" -ForegroundColor Gray

Write-Host "Restoring packages..." -ForegroundColor Gray
dotnet restore src/BeagleTerm/BeagleTerm.csproj
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($NoWatch) {
    Write-Host "Starting backend on port $Port..." -ForegroundColor Cyan
    dotnet run --project src/BeagleTerm/BeagleTerm.csproj -p:SkipFrontend=true --no-restore -- --dev-server --port $Port
} else {
    Write-Host "Starting backend (watch mode) on port $Port..." -ForegroundColor Cyan
    dotnet watch run --non-interactive --project src/BeagleTerm/BeagleTerm.csproj -p:SkipFrontend=true --no-restore -- --dev-server --port $Port
}
