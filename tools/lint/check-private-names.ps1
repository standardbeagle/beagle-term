<#
.SYNOPSIS
    Fails when a tracked text file names private infrastructure (a machine, a tailnet address, a
    personal mailbox, a client project). Windows twin of check-private-names.sh.

.DESCRIPTION
    The names live in tools/lint/private-names.txt, hashed, so the list does not publish what it
    guards; see the header of that file for the format and for what counts as a match.

    Exit code: 0 = clean, 1 = a private name was found, 2 = usage / environment error.

.EXAMPLE
    pwsh tools/lint/check-private-names.ps1
    pwsh tools/lint/check-private-names.ps1 -Files docs/a.md, src/b.ts
    pwsh tools/lint/check-private-names.ps1 -Hash 'name'
#>
[CmdletBinding()]
param(
    [string[]] $Files,
    [string] $Hash
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$list = if ($env:PRIVATE_NAMES_FILE) { $env:PRIVATE_NAMES_FILE } else { Join-Path $PSScriptRoot 'private-names.txt' }
$sha = [System.Security.Cryptography.SHA256]::Create()

function Get-Sha256Hex([string] $text) {
    $bytes = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($text))
    return -join ($bytes | ForEach-Object { $_.ToString('x2') })
}

if ($Hash) {
    "sha256:$(Get-Sha256Hex $Hash.ToLowerInvariant())  # <what it is>"
    exit 0
}

if (-not (Test-Path $list)) { Write-Error "check-private-names: no list at $list"; exit 2 }

$hashes = [System.Collections.Generic.HashSet[string]]::new()
$regexes = [System.Collections.Generic.List[regex]]::new()
$n = 0
foreach ($raw in [System.IO.File]::ReadAllLines($list)) {
    $n++
    $line = ($raw -replace '\s+#.*$', '').Trim()
    if ($line -eq '' -or $line.StartsWith('#')) { continue }
    if ($line -match '^sha256:([0-9a-fA-F]{64})$') { [void]$hashes.Add($Matches[1].ToLowerInvariant()) }
    elseif ($line -match '^regex:(.+)$') { $regexes.Add([regex]::new($Matches[1])) }
    else { Write-Error "${list}: cannot read line ${n}: $line"; exit 2 }
}

# The pieces of one word that are checked against the hashes (see private-names.txt).
function Get-Pieces([string] $word) {
    $out = [System.Collections.Generic.HashSet[string]]::new()
    $segs = @($word -split '[/\\]+' | Where-Object { $_ })
    for ($i = 0; $i -lt $segs.Count; $i++) {
        if ($i -gt 0) { [void]$out.Add("$($segs[$i-1])/$($segs[$i])") }
        foreach ($part in @($segs[$i]) + @($segs[$i] -split '@')) {
            foreach ($piece in @($part, ($part -split '\.')[0])) {
                $p = $piece -replace '^[._:-]+', '' -replace '[._:-]+$', ''
                if (-not $p) { continue }
                [void]$out.Add($p)
                $h = $p -split '-'
                if ($h.Count -lt 2 -or $h.Count -gt 8) { continue }
                for ($a = 0; $a -lt $h.Count; $a++) {
                    for ($b = $a; $b -lt $h.Count; $b++) { [void]$out.Add(($h[$a..$b]) -join '-') }
                }
            }
        }
    }
    return $out
}

Push-Location $repoRoot
try {
    if (-not $Files) { $Files = @(git ls-files) }
    $wordRx = [regex]'[A-Za-z0-9][A-Za-z0-9._@/\\-]*'
    $seen = [System.Collections.Generic.Dictionary[string, object]]::new()   # word -> the pieces of it that are private
    $found = $false
    foreach ($file in $Files) {
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
        $bytes = [System.IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $file).Path)
        if ([Array]::IndexOf($bytes, [byte]0, 0, [Math]::Min($bytes.Length, 8000)) -ge 0) { continue }  # binary
        $lines = [System.Text.Encoding]::UTF8.GetString($bytes) -split "`n"
        for ($ln = 0; $ln -lt $lines.Count; $ln++) {
            $line = $lines[$ln]
            foreach ($re in $regexes) {
                foreach ($m in $re.Matches($line)) { "${file}:$($ln + 1): $($m.Value)"; $found = $true }
            }
            if ($hashes.Count -eq 0) { continue }
            foreach ($m in $wordRx.Matches($line)) {
                $w = $m.Value
                if (-not $seen.ContainsKey($w)) {
                    $seen[$w] = @(Get-Pieces $w | Where-Object { $hashes.Contains((Get-Sha256Hex $_.ToLowerInvariant())) })
                }
                foreach ($p in $seen[$w]) { "${file}:$($ln + 1): $p"; $found = $true }
            }
        }
    }
} finally {
    Pop-Location
}

if ($found) {
    [Console]::Error.WriteLine("`ncheck-private-names: private names found (list: tools/lint/private-names.txt).")
    [Console]::Error.WriteLine('Use the public aliases: basehub, basebox, buildhostN, 100.64.0.x, /home/dev.')
    exit 1
}
'check-private-names: clean'
exit 0
