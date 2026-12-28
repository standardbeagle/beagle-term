# List every Windows program file and script of a package with its Authenticode signer, and fail a signed build that
# carries one without a valid signature (docs/design/windows-local-persistence.md 7.1). A company's AppLocker or App
# Control publisher rule lets through only what is signed: one missed DLL is an app that starts and then breaks.
#
#   pwsh scripts/check-signatures.ps1 -Path publish\win-x64 [-Out files.tsv] [-MustBeSigned]
#
# A build with no signature by its own publisher is unsigned as a whole: listed and said, not judged, unless -MustBeSigned.
param(
    [Parameter(Mandatory)][string]$Path,
    [string]$Out,
    [switch]$MustBeSigned
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Authenticode signatures can be read on Windows only' }
$root = (Resolve-Path -LiteralPath $Path).ProviderPath.TrimEnd('\')

# By content, not by name: a program can have any extension (.node, .pyd), and a .dll can be text.
function Test-ProgramFile([string]$File) {
    $s = [IO.File]::OpenRead($File)
    try { $s.ReadByte() -eq 0x4D -and $s.ReadByte() -eq 0x5A } finally { $s.Dispose() }
}

$files = foreach ($f in Get-ChildItem -LiteralPath $root -Recurse -File -Force) {
    $relative = $f.FullName.Substring($root.Length + 1)
    # Payloads for Linux and macOS hosts: Windows never loads them.
    if ($relative -match '(^|\\)session-server\\(linux|osx)[^\\]*\\') { continue }
    # .cmd and .bat take no signature, so a signed build with one fails: such a file has to go.
    $kind = if ($f.Extension -in '.ps1', '.psm1', '.psd1', '.ps1xml', '.cdxml', '.vbs', '.msi', '.cmd', '.bat') { 'script' } elseif (Test-ProgramFile $f.FullName) { 'program' } else { continue }
    $sig = Get-AuthenticodeSignature -LiteralPath $f.FullName
    $signer = if ($sig.SignerCertificate) { $sig.SignerCertificate.GetNameInfo('SimpleName', $false) } else { '' }
    [pscustomobject]@{ File = $relative; Kind = $kind; Status = "$($sig.Status)"; Signer = $signer }
}
$files = @($files | Sort-Object File)
$main = $files | Where-Object File -Match '(^|\\)BeagleTerm\.exe$' | Select-Object -First 1
if (-not $main) { throw "no BeagleTerm.exe under $root" }
if ($Out) { $files | ConvertTo-Csv -Delimiter "`t" -UseQuotes AsNeeded | Set-Content -LiteralPath $Out -Encoding utf8 }

"$($files.Count) program files and scripts"
$files | Where-Object Status -eq 'Valid' | Group-Object Signer | Sort-Object Count -Descending | ForEach-Object { "  $($_.Count) signed by $($_.Name)" }
$bad = @($files | Where-Object Status -ne 'Valid')
if ($main.Status -ne 'Valid' -and -not $MustBeSigned) {
    "This build is unsigned: $($bad.Count) files have no valid signature. A company that allows programs by publisher will block it."
    exit 0
}
if ($bad.Count -gt 0) {
    $bad | ForEach-Object { "  $($_.Status): $($_.File)" }
    throw "$($bad.Count) files of a signed build have no valid signature; a publisher rule would block them"
}
'Every one has a valid signature.'
