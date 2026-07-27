# Start dev servers for E2E testing on Windows
# Run this script in PowerShell from the project root directory:
#   ./scripts/e2e-dev.ps1
#
# Then run tests from WSL: cd tests/playwright && pnpm test

param(
    [switch]$Stop
)

if ($Stop) {
    Write-Host "Stopping dev servers..." -ForegroundColor Yellow
    Get-Process -Name "dotnet" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -like "*BeagleTerm*" } | Stop-Process -Force
    Get-Process -Name "node" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -like "*vite*" } | Stop-Process -Force
    Write-Host "Dev servers stopped." -ForegroundColor Green
    exit 0
}

Write-Host "Starting BeagleTerm dev servers for E2E testing..." -ForegroundColor Cyan
Write-Host "Project root: $PWD" -ForegroundColor Gray

# Check if already running
$backend = Get-NetTCPConnection -LocalPort 5280 -ErrorAction SilentlyContinue
$frontend = Get-NetTCPConnection -LocalPort 5273 -ErrorAction SilentlyContinue

if ($backend) {
    Write-Host "Backend already running on port 5280" -ForegroundColor Yellow
} else {
    Write-Host "Starting backend on port 5280..." -ForegroundColor Yellow
    Start-Process -FilePath "dotnet" -ArgumentList "run", "--project", "src/BeagleTerm/BeagleTerm.csproj", "-p:SkipFrontend=true", "--", "--dev-server", "--port", "5280"
}

if ($frontend) {
    Write-Host "Frontend already running on port 5273" -ForegroundColor Yellow
} else {
    Write-Host "Starting frontend on port 5273..." -ForegroundColor Yellow
    Push-Location src/BeagleTerm.Frontend
    Start-Process -FilePath "cmd" -ArgumentList "/c", "npm run dev"
    Pop-Location
}

# Wait for servers
Write-Host "Waiting for servers to be ready..." -ForegroundColor Gray
$maxWait = 30
$waited = 0
while ($waited -lt $maxWait) {
    $backend = Get-NetTCPConnection -LocalPort 5280 -ErrorAction SilentlyContinue
    $frontend = Get-NetTCPConnection -LocalPort 5273 -ErrorAction SilentlyContinue
    if ($backend -and $frontend) {
        break
    }
    Start-Sleep -Seconds 1
    $waited++
}

Write-Host @"

========================================
Dev servers are ready!
  Backend:  http://localhost:5280
  Frontend: http://localhost:5273

From WSL, run tests with:
  cd tests/playwright && pnpm test

To stop servers:
  ./scripts/e2e-dev.ps1 -Stop
========================================
"@ -ForegroundColor Green
