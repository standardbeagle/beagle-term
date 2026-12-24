# Install or upgrade BeagleTerm on Windows, silently and without admin rights.
#
#   irm https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.ps1 | iex
#
# Works in Windows PowerShell 5.1 and PowerShell 7. What it does:
#   1. picks the release: the newest one that carries a Windows Setup.exe (a prerelease included, since
#      GitHub's releases/latest skips prereleases), or $env:BEAGLETERM_VERSION / -Version;
#   2. downloads BeagleTerm-[beta-]win-Setup.exe and the release's SHA256SUMS, and refuses a mismatch;
#   3. runs the per-user Velopack installer silently (%LOCALAPPDATA%\BeagleTerm, no elevation). Over an
#      existing install it upgrades; from then on the app updates itself from the signed feed;
#   4. puts %LOCALAPPDATA%\BeagleTerm\current on your user PATH, so `bctl` (and `BeagleTerm`) work in any
#      terminal and follow the app's own updates;
#   5. starts BeagleTerm.
#
# A download made this way carries no "mark of the web", so SmartScreen does not stop the unsigned installer;
# the checksum above is what vouches for it.
#
# Settings, for `irm | iex` (which cannot pass parameters):
#   $env:BEAGLETERM_VERSION = 'v1.2.0'   a release tag (default: the newest)
#   $env:BEAGLETERM_NO_LAUNCH = '1'      do not start BeagleTerm at the end
#   $env:BEAGLETERM_NO_PATH = '1'        do not change the user PATH
#   $env:BEAGLETERM_DRY_RUN = '1'        print what would be done and change nothing
# Or save the script and run it: .\install.ps1 -Version v1.2.0 -NoLaunch -NoPath -DryRun
# For tests and mirrors: $env:BEAGLETERM_BASE_URL (assets from there, no version lookup), $env:BEAGLETERM_API_URL.

function Install-BeagleTerm {
    [CmdletBinding()]
    param(
        [string]$Version = $env:BEAGLETERM_VERSION,
        [switch]$NoLaunch = ($env:BEAGLETERM_NO_LAUNCH -eq '1'),
        [switch]$NoPath = ($env:BEAGLETERM_NO_PATH -eq '1'),
        [switch]$DryRun = ($env:BEAGLETERM_DRY_RUN -eq '1')
    )
    $ErrorActionPreference = 'Stop'
    # Windows PowerShell 5.1 draws a progress bar per byte (slow) and may not offer TLS 1.2 by default.
    $ProgressPreference = 'SilentlyContinue'
    try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 } catch { }

    $repo = 'https://github.com/standardbeagle/beagle-term-releases/releases'
    $api = if ($env:BEAGLETERM_API_URL) { $env:BEAGLETERM_API_URL } else { 'https://api.github.com/repos/standardbeagle/beagle-term-releases/releases?per_page=30' }
    $headers = @{ 'User-Agent' = 'BeagleTerm-installer'; 'Accept' = 'application/vnd.github+json' }

    if (-not [Environment]::Is64BitOperatingSystem) { throw 'BeagleTerm needs 64-bit Windows.' }
    if ($Version -and $Version -notmatch '^v') { $Version = "v$Version" }

    $asset = $null
    if ($env:BEAGLETERM_BASE_URL) {
        $base = $env:BEAGLETERM_BASE_URL.TrimEnd('/')
        $asset = if ($Version -match '-') { 'BeagleTerm-beta-win-Setup.exe' } else { 'BeagleTerm-win-Setup.exe' }
        if ($env:BEAGLETERM_ASSET) { $asset = $env:BEAGLETERM_ASSET }
    } else {
        $json = $null
        try {
            $json = (Invoke-WebRequest -UseBasicParsing -Headers $headers -Uri $api).Content
        } catch {
            if (-not $Version) {
                # The API allows 60 anonymous requests an hour per address, which people behind one address
                # share. The release feed has no such limit but names only tags, newest first: ask for each
                # one's Setup.exe, and hand the answer on as the link the list would have held.
                $why = $_.Exception.Message
                $agent = @{ 'User-Agent' = 'BeagleTerm-installer' }
                try { $feed = (Invoke-WebRequest -UseBasicParsing -Headers $agent -Uri "$repo.atom").Content } catch { $feed = '' }
                foreach ($t in [regex]::Matches([string]$feed, 'href="[^"]*/releases/tag/([^"]+)"')) {
                    foreach ($name in 'BeagleTerm-win-Setup.exe', 'BeagleTerm-beta-win-Setup.exe') {
                        $url = "$repo/download/$($t.Groups[1].Value)/$name"
                        try { $null = Invoke-WebRequest -UseBasicParsing -Headers $agent -Method Head -Uri $url; $json = $url; break } catch { }
                    }
                    if ($json) { break }
                }
                if (-not $json) { throw "Could not read the release list at $api ($why). Set `$env:BEAGLETERM_VERSION to a release tag from $repo and run again." }
            }
        }
        # The newest release (the list is newest first) that carries a Setup.exe; each download URL names its tag.
        $pattern = if ($Version) { "releases/download/$([regex]::Escape($Version))/(BeagleTerm-(beta-)?win-Setup\.exe)" } else { 'releases/download/([^/"]+)/(BeagleTerm-(beta-)?win-Setup\.exe)' }
        $m = if ($json) { [regex]::Match($json, $pattern) } else { $null }
        if ($m -and $m.Success) {
            if ($Version) { $asset = $m.Groups[1].Value } else { $Version = $m.Groups[1].Value; $asset = $m.Groups[2].Value }
        } elseif ($Version) {
            # Not in the first page of the list (or the list was unreadable): the channel is in the tag.
            $asset = if ($Version -match '-') { 'BeagleTerm-beta-win-Setup.exe' } else { 'BeagleTerm-win-Setup.exe' }
        } else {
            throw "No release with a Windows installer found at $api. Set `$env:BEAGLETERM_VERSION to a release tag from $repo."
        }
        $base = "$repo/download/$Version"
    }

    $root = Join-Path $env:LOCALAPPDATA 'BeagleTerm'
    $current = Join-Path $root 'current'
    Write-Host "BeagleTerm $Version ($asset)"
    Write-Host "  installs into $root (per user, no admin rights)"

    if ($DryRun) {
        Write-Host "  [dry-run] download $base/$asset and $base/SHA256SUMS, verify the checksum"
        Write-Host "  [dry-run] run $asset --silent"
        if (-not $NoPath) { Write-Host "  [dry-run] add $current to the user PATH" }
        if (-not $NoLaunch) { Write-Host "  [dry-run] start BeagleTerm" }
        return
    }

    $tmp = Join-Path ([IO.Path]::GetTempPath()) ("beagleterm-install-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmp | Out-Null
    try {
        $setup = Join-Path $tmp $asset
        $sums = Join-Path $tmp 'SHA256SUMS'
        Write-Host "Downloading $asset"
        Invoke-WebRequest -UseBasicParsing -Headers @{ 'User-Agent' = 'BeagleTerm-installer' } -Uri "$base/$asset" -OutFile $setup
        Invoke-WebRequest -UseBasicParsing -Headers @{ 'User-Agent' = 'BeagleTerm-installer' } -Uri "$base/SHA256SUMS" -OutFile $sums
        $want = $null
        foreach ($line in [IO.File]::ReadAllLines($sums)) {
            $parts = $line.Trim() -split '\s+', 2
            if ($parts.Count -eq 2 -and $parts[1].TrimStart('*') -eq $asset) { $want = $parts[0].ToLowerInvariant() }
        }
        if (-not $want) { throw "SHA256SUMS has no entry for $asset; nothing was installed." }
        $got = (Get-FileHash -Algorithm SHA256 -Path $setup).Hash.ToLowerInvariant()
        if ($got -ne $want) { throw "Checksum mismatch for $asset (expected $want, got $got); nothing was installed." }
        Write-Host 'Checksum verified'
        $sig = Get-AuthenticodeSignature -FilePath $setup
        if ($sig.Status -eq 'Valid') { Write-Host "Signed by $($sig.SignerCertificate.Subject)" }

        Write-Host 'Installing (silent)'
        $p = Start-Process -FilePath $setup -ArgumentList '--silent' -PassThru -Wait
        if ($p.ExitCode -ne 0) { throw "$asset exited with code $($p.ExitCode); see %LOCALAPPDATA%\BeagleTerm\velopack*.log" }
        if (-not (Test-Path (Join-Path $current 'BeagleTerm.exe'))) { throw "The installer finished but $current\BeagleTerm.exe is missing." }
        Write-Host "Installed into $root"
    } finally {
        Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
    }

    if (-not $NoPath) {
        $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
        $entries = @(); if ($userPath) { $entries = $userPath -split ';' | Where-Object { $_ } }
        if ($entries -notcontains $current) {
            # SetEnvironmentVariable broadcasts the change: terminals opened from now on see it.
            [Environment]::SetEnvironmentVariable('Path', (($entries + $current) -join ';'), 'User')
            Write-Host "Added $current to your user PATH (bctl, BeagleTerm); open a new terminal to use it."
        }
        if (($env:Path -split ';') -notcontains $current) { $env:Path = "$env:Path;$current" }
    }

    Write-Host ''
    Write-Host 'BeagleTerm is installed and updates itself. Start it from the Start menu, or run: BeagleTerm'
    Write-Host 'Next: type  /wsl  or  /workspace user@host  in its prompt to open a session on another machine,'
    Write-Host 'and run  claude  (or another agent) in any terminal. Guide: https://dev.standardbeagle.com/beagle-term/guide/first-session/'

    if (-not $NoLaunch) {
        # Velopack's Setup may already have started it; never start a second window.
        Start-Sleep -Seconds 2
        $running = Get-Process -Name BeagleTerm -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) }
        if (-not $running) { Start-Process -FilePath (Join-Path $current 'BeagleTerm.exe') -WorkingDirectory $env:USERPROFILE }
    }
}

# Saved and run as a file, the script's own arguments go through; piped into iex there are none.
if ($MyInvocation.InvocationName -ne '' -and $MyInvocation.MyCommand.Path) { Install-BeagleTerm @args } else { Install-BeagleTerm }
