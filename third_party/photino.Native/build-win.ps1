# Rebuild win-x64/Photino.Native.dll from upstream Photino.Native at the vendored tag plus the
# patches in this directory. See README.md for why this exists.
#
#   pwsh third_party/photino.Native/build-win.ps1
#
# Needs: network (GitHub + nuget.org), MSBuild with an MSVC v142+ x64 toolset and a Windows 10
# SDK. Writes only into a temp work directory and win-x64/ here.

param(
    [string]$Tag = 'v4.0.22',
    [string]$Commit = '3ba4b937d6337b5c58344445db08a5a9a63f07c8',
    [string]$PlatformToolset = 'v142',
    [string]$WindowsSdk = '10.0.19041.0',
    [string]$WorkDir = (Join-Path ([System.IO.Path]::GetTempPath()) 'beagle-photino-native-build')
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw 'vswhere.exe not found: install Visual Studio (Build Tools) with the C++ workload' }
$msbuild = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
    -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw 'No MSBuild with the MSVC x64 toolset found (Microsoft.VisualStudio.Component.VC.Tools.x86.x64)' }

if (Test-Path $WorkDir) { Remove-Item $WorkDir -Recurse -Force }
New-Item -ItemType Directory -Force $WorkDir | Out-Null

# Source at the pinned commit (the tag is recorded for humans; the commit is what is fetched).
$zip = Join-Path $WorkDir 'src.zip'
Invoke-WebRequest "https://github.com/tryphotino/photino.Native/archive/$Commit.zip" -OutFile $zip
Expand-Archive $zip $WorkDir
$unpacked = Get-ChildItem $WorkDir -Directory | Where-Object Name -like 'photino.Native-*' | Select-Object -First 1
if (-not $unpacked) { throw "archive for $Commit did not unpack as expected" }
# A short name: the archive's own (photino.Native-<40-char sha>) puts the WebView2 targets past
# MAX_PATH under a temp directory, and MSBuild then reports the package as missing.
$src = Rename-Item $unpacked.FullName 's' -PassThru

# Patches, in name order.
Push-Location $src.FullName
try {
    foreach ($patch in Get-ChildItem $here -Filter '*.patch' | Sort-Object Name) {
        & git apply --ignore-whitespace --whitespace=nowarn $patch.FullName
        if ($LASTEXITCODE -ne 0) { throw "patch did not apply: $($patch.Name)" }
        Write-Host "applied $($patch.Name)"
    }
} finally { Pop-Location }

# packages.config restore, by hand: the two native packages unpacked where the vcxproj imports them.
[xml]$config = Get-Content (Join-Path $src.FullName 'Photino.Native/packages.config')
foreach ($pkg in $config.packages.package) {
    $id = $pkg.id; $ver = $pkg.version; $lid = $id.ToLowerInvariant()
    $nupkg = Join-Path $WorkDir "$id.$ver.zip"
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/$lid/$ver/$lid.$ver.nupkg" -OutFile $nupkg
    Expand-Archive $nupkg (Join-Path $src.FullName "packages/$id.$ver")
}

& $msbuild (Join-Path $src.FullName 'Photino.Native/Photino.Native.vcxproj') `
    /p:Configuration=Release /p:Platform=x64 `
    /p:PlatformToolset=$PlatformToolset /p:WindowsTargetPlatformVersion=$WindowsSdk `
    "/p:SolutionDir=$($src.FullName)\" /m /nologo /v:minimal
if ($LASTEXITCODE -ne 0) { throw "MSBuild failed ($LASTEXITCODE)" }

$built = Join-Path $src.FullName 'Photino.Native/x64/Release/Photino.Native.dll'
$dest = Join-Path $here 'win-x64'
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item $built (Join-Path $dest 'Photino.Native.dll') -Force
$hash = (Get-FileHash (Join-Path $dest 'Photino.Native.dll') -Algorithm SHA256).Hash
Write-Host "win-x64/Photino.Native.dll rebuilt from $Tag ($Commit): SHA256 $hash" -ForegroundColor Green
