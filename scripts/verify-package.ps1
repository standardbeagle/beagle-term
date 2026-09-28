# Verify a published BeagleTerm package is actually shippable.
#
#   pwsh scripts/verify-package.ps1 -Path publish/win-x64
#
# Exits non-zero and lists every problem found. This is the ONE implementation of package
# verification: scripts/publish-windows.ps1 calls it, and scripts/build.sh calls it once per
# RID via pwsh (a build.sh prerequisite). Nothing re-implements this list.
#
# Every check here corresponds to a failure that has actually shipped — a package that
# builds, installs, and opens a window, then dies at the first thing the user does. The
# point is to make those loud at build time instead of at run time on someone's machine.

param(
    [Parameter(Mandatory = $true)] [string]$Path,
    [string]$Rid = 'win-x64'
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $Path)) { throw "No such package directory: $Path" }
$Path = (Resolve-Path $Path).Path

$appBin = if ($Rid -like 'win-*') { 'BeagleTerm.exe' } else { 'BeagleTerm' }
$problems = @()

# app binary · frontend (no wwwroot = empty window) · PowerShell SDK ·
# local session server (absent = "Local SessionServer bridge is not available" on every
# local session, which is what a shipped Windows build did until this check existed).
# LocalSessionBridge launches the server with `dotnet exec <dll>`, which refuses to start
# without the .runtimeconfig.json (no runtime to pick) and the .deps.json (no assembly
# graph) beside it — so the DLL alone is the same dead bridge with a different error.
foreach ($required in @($appBin, 'wwwroot/index.html', 'System.Management.Automation.dll',
                        'BeagleTerm.SessionServer.dll',
                        'BeagleTerm.SessionServer.runtimeconfig.json',
                        'BeagleTerm.SessionServer.deps.json')) {
    if (-not (Test-Path (Join-Path $Path $required))) { $problems += "missing $required" }
}

# The frontend actually LOADS. index.html existing proves nothing: dotnet publish can copy a
# rewritten index.html without the bundle it references (the content-file list is fixed before
# the frontend build runs), and the result launches a window that is blank forever. Checking the
# reference resolves turns that silent failure into a build failure.
$indexPath = Join-Path $Path 'wwwroot/index.html'
if (Test-Path $indexPath) {
    $indexHtml = Get-Content $indexPath -Raw
    foreach ($m in [regex]::Matches($indexHtml, '(?:src|href)="\./(assets/[^"]+)"')) {
        # Forward slashes throughout: .NET path APIs accept them on Windows, and a backslash
        # substitution here is exactly the kind of quoting that silently produced "assetsmain-*.js".
        $asset = Join-Path $Path ('wwwroot/' + $m.Groups[1].Value)
        if (-not (Test-Path $asset)) {
            $problems += "index.html references $($m.Groups[1].Value), which is not in the package"
        }
    }
}

# Remote-deploy payloads plus the hash stale-binary detection compares. Without the .hash
# the remote silently keeps running an old server forever.
foreach ($variant in @('linux-x64', 'linux-x64-fd')) {
    if (-not (Test-Path (Join-Path $Path "session-server/$variant/BeagleTerm.SessionServer.dll"))) {
        $problems += "missing embedded session-server/$variant"
    }
    if (-not (Test-Path (Join-Path $Path "session-server/$variant.hash"))) {
        $problems += "missing session-server/$variant.hash"
    }
}

# Native SQLite must ride along or db.connect degrades to CapabilityUnavailable on the
# remote with nothing explaining why.
foreach ($variant in @('linux-x64', 'linux-x64-fd')) {
    $dir = Join-Path $Path "session-server/$variant"
    if (Test-Path $dir) {
        foreach ($lib in @('libe_sqlite3.so', 'Microsoft.Data.Sqlite.dll')) {
            if (-not (Test-Path (Join-Path $dir $lib))) { $problems += "session-server/$variant missing $lib" }
        }
    }
}

# PublishSingleFile breaks the PowerShell SDK (PSSnapInReader needs Assembly.Location).
# A bundled package shows up as an app dir with almost no DLLs.
$dllCount = (Get-ChildItem $Path -Filter *.dll -File -ErrorAction SilentlyContinue).Count
if ($dllCount -lt 20) {
    $problems += "only $dllCount top-level DLLs — looks single-file/bundled, which breaks the PowerShell SDK"
}

if ($problems) {
    Write-Host "Package verification FAILED for $Path" -ForegroundColor Red
    $problems | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    exit 1
}

Write-Host "Package verified: $Path ($dllCount top-level DLLs)" -ForegroundColor Green
exit 0
