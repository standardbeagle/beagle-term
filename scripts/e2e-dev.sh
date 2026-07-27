#!/bin/bash
# E2E Test Helper for WSL
#
# Dev servers must be started on Windows PowerShell (not from WSL) because
# Windows dotnet cannot build/run projects from WSL filesystem paths.
#
# INSTRUCTIONS:
# 1. Open Windows PowerShell and cd to the project directory
# 2. Run: ./scripts/e2e-dev.ps1
# 3. Come back to WSL and run: cd tests/playwright && pnpm test
#
# Alternatively, start servers manually on Windows:
#   Backend:  dotnet run --project src/BeagleTerm/BeagleTerm.csproj -p:SkipFrontend=true -- --dev-server --port 5280
#   Frontend: cd src/BeagleTerm.Frontend && npm run dev

# Check server status
check_servers() {
    BACKEND=$(curl -s -o /dev/null -w "%{http_code}" http://localhost:5280 2>/dev/null || echo "000")
    FRONTEND=$(curl -s -o /dev/null -w "%{http_code}" http://localhost:5273 2>/dev/null || echo "000")

    echo "Server Status:"
    echo "  Backend (5280):  $([ "$BACKEND" != "000" ] && echo "✓ Running" || echo "✗ Not running")"
    echo "  Frontend (5273): $([ "$FRONTEND" != "000" ] && echo "✓ Running" || echo "✗ Not running")"
    echo ""

    if [ "$FRONTEND" = "000" ] || [ "$BACKEND" = "000" ]; then
        echo "To start servers on Windows PowerShell:"
        echo "  cd $(wslpath -w "$(pwd)")"
        echo "  ./scripts/e2e-dev.ps1"
        echo ""
        echo "Then run tests: cd tests/playwright && pnpm test"
        return 1
    fi
    return 0
}

# Main
echo "=== BeagleTerm E2E Test Helper ==="
echo ""

if check_servers; then
    echo "All servers running. You can now run:"
    echo "  cd tests/playwright && pnpm test"
fi
