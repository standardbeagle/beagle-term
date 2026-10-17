---
id: installation
title: Installation
sidebar_position: 1
---

# Installation

## Prerequisites

- **.NET 10 SDK** (for building from source)
- **Node.js** 18+ (for frontend)
- **PowerShell** 7+ (required for full functionality)

## Platform-Specific Requirements

### Windows
- PowerShell 7 or later
- Visual Studio Build Tools (for native modules)

### macOS
- Xcode Command Line Tools
- Homebrew (recommended)

### Linux
- libgtk-3-dev
- libwebkit2gtk-4.0-dev

## Install from Source

```bash
# Clone the repository
git clone https://github.com/standardbeagle/beagle-term.git
cd beagle-term

# Install frontend dependencies (pnpm; the build also does this, frozen to the lockfile)
pnpm --dir src/BeagleTerm.Frontend install --frozen-lockfile

# Build and run in development mode
dotnet run --project src/BeagleTerm
```

## Install Pre-built Release

Download the latest release from the [GitHub Releases](https://github.com/standardbeagle/beagle-term/releases) page.

### Windows (MSI)
```powershell
# Download and run the MSI installer
```

### macOS (DMG)
```bash
# Mount DMG and drag to Applications
```

### Linux (AppImage)
```bash
chmod +x BeagleTerm-x86_64.AppImage
./BeagleTerm-x86_64.AppImage
```

## Verify Installation

Run the verification command:

```powershell
beagle-term --version
```

Expected output:
```
BeagleTerm v1.0.0
Build: abc1234
.NET Version: 10.0.x
```

## Development Setup

### Development Mode

```bash
# Run the backend with the Vite dev server for hot reload
dotnet run --project src/BeagleTerm -- --dev
```

This starts both the .NET backend and Svelte frontend with live reload.

### Running Tests

```bash
# Backend tests
dotnet test tests/BeagleTerm.Tests

# Frontend tests
npm test
```

For reproducible backend restores, packages come only from NuGet.org and the
checked-in lock files are authoritative. Run `dotnet restore --locked-mode`.

If a running application has locked the normal `bin` or `obj` output, provide an
absolute, disposable directory outside the checkout. `IsolatedBuildRoot` only
isolates build intermediates and outputs; it intentionally continues to use the
normal NuGet package cache. Relative paths and paths that resolve to the checkout
or one of its descendants are rejected on every platform.

```powershell
$isolationRoot = Join-Path ([System.IO.Path]::GetTempPath()) "beagle-term-build"
dotnet restore tests/BeagleTerm.Tests --locked-mode -p:IsolatedBuildRoot=$isolationRoot
dotnet test tests/BeagleTerm.Tests -p:IsolatedBuildRoot=$isolationRoot --no-restore
Remove-Item -Recurse -LiteralPath $isolationRoot
```

The lock files cover the default restore. Publishing for a runtime identifier
may introduce RID-specific dependencies; validate and commit any intentional
lock-file update before using `--locked-mode` for that RID.

## Next Steps

- [Configuration](/getting-started/configuration): Configure BeagleTerm
- [Quick Start](/getting-started/quick-start): Learn the basics
