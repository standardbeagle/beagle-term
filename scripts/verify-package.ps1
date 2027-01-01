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
    [string]$Rid = 'win-x64',
    # Artifact checks only. For a package directory whose daemon must not be started here.
    [switch]$SkipSmoke,
    # The builders pass it: the app's own session server must be machine code (Precompile.targets). Not the default,
    # because a package from before that, or one built with BEAGLE_PRECOMPILE=off, is whole without it.
    [switch]$ExpectPrecompiled,
    # The builders pass it: the payloads for WSL/SSH hosts are machine code ('on') or not ('off',
    # BEAGLE_PRECOMPILE_PAYLOAD). Unchecked by default, for the same reason as above.
    [ValidateSet('on', 'off')][string]$PayloadPrecompiled,
    # The Windows builders pass it: the package carries the .NET runtime, for the app and for the PTY host. Not the default,
    # because a release from before that is whole without it.
    [switch]$ExpectSelfContained,
    # Only the machine-code checks (scripts/tests/precompiled.test.sh, on a stand-in package).
    [switch]$PrecompiledOnly
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $Path)) { throw "No such package directory: $Path" }
$Path = (Resolve-Path $Path).Path

$appBin = if ($Rid -like 'win-*') { 'BeagleTerm.exe' } else { 'BeagleTerm' }
$problems = @()

# Precompile.targets makes our files, PowerShell and ps-bash machine code, for the server beside the app and for the
# payloads uploaded to WSL/SSH hosts.
$precompilable = '^(BeagleTerm|XTerm|PsBash|Microsoft\.PowerShell)\.|^System\.Management\.Automation\.dll$'
function Test-MachineCode([byte[]]$Content) {
    $stream = [System.IO.MemoryStream]::new($Content)
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        return $pe.HasMetadata -and $pe.PEHeaders.CorHeader.ManagedNativeHeaderDirectory.Size -gt 0
    } catch [System.BadImageFormatException] { return $false } finally { $stream.Dispose() }
}
# The servers for WSL/SSH hosts are in the package as archives only. Each is read once: the size of every file, and the
# content of those that the checks below look into.
$servers = [ordered]@{}
foreach ($archive in @(Get-ChildItem (Join-Path $Path 'session-server') -File -Filter *.tar.gz -ErrorAction SilentlyContinue)) {
    $files = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    $stream = [System.IO.File]::OpenRead($archive.FullName)
    try {
        $reader = [System.Formats.Tar.TarReader]::new([System.IO.Compression.GZipStream]::new($stream, [System.IO.Compression.CompressionMode]::Decompress))
        while ($entry = $reader.GetNextEntry()) {
            if ($entry.EntryType -eq 'Directory') { continue }
            $file = $entry.Name -replace '^\./'
            $name = $file.Split('/')[-1]
            $content = $null
            if (($name -match $precompilable -and $name -like '*.dll') -or $name -in 'powershell.config.json', 'hooks.json') {
                $copy = [System.IO.MemoryStream]::new()
                if ($entry.DataStream) { $entry.DataStream.CopyTo($copy) }
                $content = $copy.ToArray()
            }
            $files.Add($file, @{ Size = $entry.Length; Content = $content })
        }
        $servers[$archive.Name.Substring(0, $archive.Name.Length - '.tar.gz'.Length)] = $files
    } catch {
        $problems += "session-server/$($archive.Name) can not be read: $($_.Exception.Message)"
    } finally { $stream.Dispose() }
}
$runsFirst = @('BeagleTerm.SessionServer.dll', 'BeagleTerm.Core.dll', 'System.Management.Automation.dll')
foreach ($variant in @(if ($PayloadPrecompiled) { $servers.Keys })) {
    $files = $servers[$variant]
    if ($PayloadPrecompiled -eq 'on') {
        $plain = @($runsFirst | Where-Object { -not $files.ContainsKey($_) -or -not (Test-MachineCode $files[$_].Content) })
        if ($plain.Count) { $problems += "session-server/${variant}: $($plain -join ', ') missing or not precompiled, so a host's first connect would wait for the server to be compiled (Precompile.targets)" }
    } else {
        $grown = @($files.Keys | Where-Object { $_ -like '*.dll' -and $files[$_].Content -and (Test-MachineCode $files[$_].Content) })
        if ($grown.Count) { $problems += "session-server/$variant carries precompiled files ($(($grown | Split-Path -Leaf) -join ', ')), but BEAGLE_PRECOMPILE_PAYLOAD is off" }
    }
}
if ($ExpectPrecompiled) {
    foreach ($name in $runsFirst) {
        $file = Join-Path $Path $name
        if (-not (Test-Path $file)) { $problems += "missing $name (looked for as a precompiled file)" }
        elseif (-not (Test-MachineCode ([System.IO.File]::ReadAllBytes($file)))) { $problems += "$name is not precompiled: the first shell would wait for it to be compiled (Precompile.targets)" }
    }
}
if ($PrecompiledOnly) {
    $problems | ForEach-Object { Write-Host "  - $_" }
    if ($problems) { exit 1 }
    Write-Host 'Precompiled files are where they belong'
    exit 0
}

# app binary · frontend (no wwwroot = empty window) · PowerShell SDK ·
# local session server (absent = "Local SessionServer bridge is not available" on every
# local session, which is what a shipped Windows build did until this check existed).
# LocalSessionBridge launches the server with `dotnet exec <dll>` or as its own program, and both refuse to start
# without the .runtimeconfig.json (no runtime to pick) and the .deps.json (no assembly
# graph) beside it — so the DLL alone is the same dead bridge with a different error.
foreach ($required in @($appBin, 'wwwroot/index.html', 'wwwroot/mobile.html', 'wwwroot/changelog.json', 'System.Management.Automation.dll',
                        'BeagleTerm.SessionServer.dll',
                        'BeagleTerm.SessionServer.runtimeconfig.json',
                        'BeagleTerm.SessionServer.deps.json')) {
    if (-not (Test-Path (Join-Path $Path $required))) { $problems += "missing $required" }
}

# The PTY host (docs/design/live-upgrade.md §10): on Windows the daemon's terminals live in it, which is the only
# way they outlive a daemon upgrade. Absent, every terminal is spawned directly and an upgrade ends them all
# (recorded in the shutdown ledger) — a quiet regression nothing else would catch.
if ($Rid -like 'win-*') {
    foreach ($required in @('psbash/PsBash.psd1', 'psbash/PsBash.psm1', 'psbash/PsBash.Cmdlets.dll', 'psbash/psbash-core.id')) {
        if (-not (Test-Path (Join-Path $Path $required))) { $problems += "missing $required (the bash commands would be unpacked to %TEMP%, where company rules block scripts)" }
    }
    foreach ($required in @('ptyhost/BeagleTerm.PtyHost.dll', 'ptyhost/BeagleTerm.PtyHost.runtimeconfig.json', 'ptyhost/BeagleTerm.PtyHost.deps.json')) {
        if (-not (Test-Path (Join-Path $Path $required))) { $problems += "missing $required (the PTY host: terminals would not survive a session server upgrade)" }
    }
}

# The web host add-on (beagle-web) is OPTIONAL: a package without it is a complete BeagleTerm. What is
# never optional is that the app launches without ASP.NET Core — a framework-dependent app needs every
# framework its runtimeconfig names, so one there would stop the terminal opening on a machine with only
# the .NET runtime. And when the add-on IS shipped, it must be whole.
$appConfig = Join-Path $Path 'BeagleTerm.runtimeconfig.json'
if ((Test-Path $appConfig) -and ((Get-Content $appConfig -Raw) -match 'Microsoft\.AspNetCore')) {
    $problems += 'BeagleTerm.runtimeconfig.json names Microsoft.AspNetCore.App: the app would not launch without the ASP.NET Core runtime (that belongs to beagle-web only)'
}
$webBin = if ($Rid -like 'win-*') { 'beagle-web.exe' } else { 'beagle-web' }
$webPresent = @($webBin, 'beagle-web.dll') | Where-Object { Test-Path (Join-Path $Path $_) }
if ($webPresent) {
    foreach ($required in @('beagle-web.dll', 'beagle-web.runtimeconfig.json', 'beagle-web.deps.json')) {
        if (-not (Test-Path (Join-Path $Path $required))) { $problems += "web host add-on is incomplete: missing $required" }
    }
    $webConfig = Join-Path $Path 'beagle-web.runtimeconfig.json'
    if ((Test-Path $webConfig) -and ((Get-Content $webConfig -Raw) -notmatch 'Microsoft\.AspNetCore\.App')) {
        $problems += 'beagle-web.runtimeconfig.json does not name Microsoft.AspNetCore.App'
    }
    Write-Host "  web host add-on: present"
} else {
    Write-Host "  web host add-on: not shipped (optional)"
}

# The frontend actually LOADS. index.html existing proves nothing: dotnet publish can copy a
# rewritten index.html without the bundle it references (the content-file list is fixed before
# the frontend build runs), and the result launches a window that is blank forever. Checking the
# reference resolves turns that silent failure into a build failure.
# The same for the phone's page (mobile.html, served at /m/ by the web host add-on): a second entry with its own chunks.
foreach ($page in @('index.html', 'mobile.html')) {
    $pagePath = Join-Path $Path ('wwwroot/' + $page)
    if (-not (Test-Path $pagePath)) { continue }
    $pageHtml = Get-Content $pagePath -Raw
    foreach ($m in [regex]::Matches($pageHtml, '(?:src|href)="\./(assets/[^"]+)"')) {
        # Forward slashes throughout: .NET path APIs accept them on Windows, and a backslash
        # substitution here is exactly the kind of quoting that silently produced "assetsmain-*.js".
        $asset = Join-Path $Path ('wwwroot/' + $m.Groups[1].Value)
        if (-not (Test-Path $asset)) {
            $problems += "$page references $($m.Groups[1].Value), which is not in the package"
        }
    }
}

# The window's native host is the patched Photino.Native (third_party/photino.Native): the
# package's own leaks a UTF-16 copy of every message the GUI posts to the page, which took the
# installed app to 4.8 GB of private memory in two days. A stock binary ships silently, so compare.
if ($Rid -eq 'win-x64') {
    $photino = Join-Path $Path 'Photino.Native.dll'
    $patched = Join-Path $PSScriptRoot '../third_party/photino.Native/win-x64/Photino.Native.dll'
    if (-not (Test-Path $photino)) {
        $problems += 'missing Photino.Native.dll'
    } elseif (-not (Test-Path $patched)) {
        # Run away from a checkout (push-win's copy on the target machine, an audit of an installed
        # directory): there is nothing to compare with. The build verified it where the reference is.
        Write-Host "  (Photino.Native.dll not compared: no third_party/photino.Native beside this script)"
    } elseif ((Get-FileHash $photino).Hash -ne (Get-FileHash $patched).Hash) {
        $problems += 'Photino.Native.dll is not the patched build (third_party/photino.Native): the stock one leaks every message sent to the page and can crash in Invoke'
    }
}

# No statewalk pause points (src/BeagleTerm.SessionServer/StatewalkSeams.cs): they are compiled only in the Statewalk
# configuration the model driver builds with, and a package built from anything else carries neither the type nor a
# call to it. A daemon that has them would let a test hook stop its threads; this is the package-side half of
# StatewalkSeamsAbsentTests.
$serverDlls = [ordered]@{}
$localServerDll = Join-Path $Path 'BeagleTerm.SessionServer.dll'
if (Test-Path $localServerDll) { $serverDlls['BeagleTerm.SessionServer.dll'] = [System.IO.File]::ReadAllBytes($localServerDll) }
foreach ($variant in $servers.Keys) {
    if ($servers[$variant].ContainsKey('BeagleTerm.SessionServer.dll')) {
        $serverDlls["session-server/$variant/BeagleTerm.SessionServer.dll"] = $servers[$variant]['BeagleTerm.SessionServer.dll'].Content
    }
}
foreach ($dll in $serverDlls.Keys) {
    if ([System.Text.Encoding]::Latin1.GetString($serverDlls[$dll]).Contains('StatewalkSeams')) {
        $problems += "$dll was built with the statewalk pause points (Configuration=Statewalk): rebuild it as Release"
    }
}

# The quiet PowerShell logging config beside every SDK the package carries (PowerShellLogging.props): without it the hosted
# SDK logs each script block it judges suspicious to syslog, the user's commands included, wherever the daemon cannot write
# its own (a read-only install, a signed macOS bundle, which a runtime write would break).
function Test-QuietLogging([string]$Where, [string]$Config) {
    if (-not $Config) { "missing powershell.config.json beside the PowerShell SDK in $Where (the SDK would log script blocks to syslog)" }
    elseif (($Config | ConvertFrom-Json).LogLevel -ne 'Error') { "powershell.config.json in $Where does not set LogLevel Error" }
}
if (Test-Path (Join-Path $Path 'System.Management.Automation.dll')) {
    $problems += @(Test-QuietLogging 'the app directory' (Get-Content (Join-Path $Path 'powershell.config.json') -Raw -ErrorAction SilentlyContinue))
}
foreach ($variant in $servers.Keys) {
    $files = $servers[$variant]
    if (-not $files.ContainsKey('System.Management.Automation.dll')) { continue }
    $config = if ($files.ContainsKey('powershell.config.json')) { [System.Text.Encoding]::UTF8.GetString($files['powershell.config.json'].Content).TrimStart([char]0xFEFF) }
    $problems += @(Test-QuietLogging "session-server/$variant" $config)
}

# Each server for a WSL/SSH host once: the archive that is sent, the hash that stale-binary detection compares (without it
# the remote silently keeps running an old server forever), and the list of the archive's files, which stands in for the
# folder the archive was made from (ServerDeployment.EmbeddedServerFiles).
foreach ($folder in @(Get-ChildItem (Join-Path $Path 'session-server') -Directory -ErrorAction SilentlyContinue)) {
    $problems += "session-server/$($folder.Name) is there unpacked as well: the package carries each server once, as $($folder.Name).tar.gz"
}
foreach ($variant in @('linux-x64', 'linux-x64-fd') + @($servers.Keys) | Select-Object -Unique) {
    foreach ($part in 'tar.gz', 'hash', 'list') {
        if (-not (Test-Path (Join-Path $Path "session-server/$variant.$part"))) { $problems += "missing session-server/$variant.$part" }
    }
    $list = Join-Path $Path "session-server/$variant.list"
    if (-not $servers.Contains($variant) -or -not (Test-Path $list)) { continue }
    $packed = @($servers[$variant].GetEnumerator() | Where-Object Key -NotLike '*.pdb' | ForEach-Object { "$($_.Value.Size)`t$($_.Key)" })
    $different = @(Compare-Object $packed @(Get-Content $list) -CaseSensitive)
    if ($different.Count) {
        $problems += "session-server/$variant.list does not say what is in $variant.tar.gz ($($different.Count) lines differ, e.g. '$($different[0].InputObject)')"
    }
}
foreach ($variant in @('linux-x64', 'linux-x64-fd')) {
    $files = $servers[$variant]
    if (-not $files) { continue }
    # bctl in each host payload: a terminal on a WSL/SSH host finds it because the daemon
    # puts its own directory on PATH. Absent, the documented `bctl` command is "not found" there.
    # The beaglectl shim beside it keeps callers of the old name working while they move to bctl.
    foreach ($tool in @('bctl', 'beaglectl')) {
        if (-not $files.ContainsKey($tool)) {
            $problems += "session-server/$variant missing $tool"
        }
    }
    # The tbl command's module. Absent, `| tbl` is "not recognized" in every PowerShell terminal there.
    if (-not $files.ContainsKey('tbl/BeagleTerm.Tbl.dll')) {
        $problems += "session-server/$variant missing tbl/BeagleTerm.Tbl.dll"
    }
    # ...and its tmux shim. Absent, nothing breaks loudly: terminals are simply not tmux panes,
    # and an agent that splits panes falls back to running its teammates out of sight.
    if (-not $files.ContainsKey('tmux-shim/tmux')) {
        $problems += "session-server/$variant missing tmux-shim/tmux"
    }
    # ...and the shims that give Codex and the others BeagleTerm's tools at each start. Absent, those agents have none there.
    foreach ($agent in @('codex', 'copilot', 'goose', 'pi')) {
        if (-not $files.ContainsKey("agent-shim/$agent/$agent")) { $problems += "session-server/$variant missing agent-shim/$agent/$agent" }
    }
    if (-not $files.ContainsKey('program-ask')) {
        $problems += "session-server/$variant missing program-ask"
    }
    # ...and the agent plugin the daemon names in CLAUDE_CODE_PLUGIN_DIRS. Absent, an agent on the
    # host simply does not see BeagleTerm's skills until the user runs `bctl plugin install`.
    if (-not $files.ContainsKey('agent-plugin/beagleterm/.claude-plugin/plugin.json')) {
        $problems += "session-server/$variant missing agent-plugin/beagleterm"
    }
    # Its hooks are how a Claude terminal on that host reports activity and turns (the project view's
    # prompts) with no setup: a plugin without them is skills only, and nothing says so.
    $hooks = 'agent-plugin/beagleterm/hooks/hooks.json'
    if (-not $files.ContainsKey($hooks) -or -not [System.Text.Encoding]::UTF8.GetString($files[$hooks].Content).Contains('bctl turn hook stop')) {
        $problems += "session-server/$variant agent-plugin has no turn hooks (hooks/hooks.json)"
    }
}

# The command-line tool beside the app. The local daemon runs from this directory and puts it
# on the PATH of the terminals it spawns, so this is the whole "install".
$ctl = Join-Path $Path ($(if ($Rid -like 'win-*') { 'bctl.exe' } else { 'bctl' }))
if (-not (Test-Path $ctl)) { $problems += "missing $(Split-Path $ctl -Leaf)" }
# The tbl command's PowerShell module, which the daemon loads into the PowerShell terminals it starts (PromptTable).
if (-not (Test-Path (Join-Path $Path 'tbl/BeagleTerm.Tbl.dll'))) { $problems += 'missing tbl/BeagleTerm.Tbl.dll (the tbl command)' }
# ...and the shim for its old name, which runs that bctl.
$legacyCtl = Join-Path $Path ($(if ($Rid -like 'win-*') { 'beaglectl.exe' } else { 'beaglectl' }))
if (-not (Test-Path $legacyCtl)) { $problems += "missing $(Split-Path $legacyCtl -Leaf) (the shim for bctl's old name)" }
$shim = Join-Path $Path ($(if ($Rid -like 'win-*') { 'tmux-shim/tmux.exe' } else { 'tmux-shim/tmux' }))
if (-not (Test-Path $shim)) { $problems += "missing tmux-shim/$(Split-Path $shim -Leaf)" }
foreach ($agent in @('codex', 'copilot', 'goose', 'pi')) {
    $file = "agent-shim/$agent/$agent$(if ($Rid -like 'win-*') { '.exe' })"
    if (-not (Test-Path (Join-Path $Path $file))) { $problems += "missing $file (gives $agent BeagleTerm's tools)" }
}
$ask = Join-Path $Path ($(if ($Rid -like 'win-*') { 'program-ask.exe' } else { 'program-ask' }))
if (-not (Test-Path $ask)) { $problems += "missing $(Split-Path $ask -Leaf) (the Program Question helper)" }
if (-not (Test-Path (Join-Path $Path 'agent-plugin/beagleterm/.claude-plugin/plugin.json'))) {
    $problems += 'missing agent-plugin/beagleterm'
}
$localHooks = Join-Path $Path 'agent-plugin/beagleterm/hooks/hooks.json'
if (-not (Test-Path $localHooks) -or -not (Select-String -Path $localHooks -SimpleMatch 'bctl turn hook stop' -Quiet)) {
    $problems += 'agent-plugin has no turn hooks (hooks/hooks.json)'
}

# The third-party notices (Porta.Pty, ConPTY, XTerm.NET are MIT-licensed on condition they travel).
if (-not (Test-Path (Join-Path $Path 'NOTICE'))) { $problems += 'missing NOTICE' }
if ((Test-Path (Join-Path $Path 'NOTICE')) -and -not (Select-String -Path (Join-Path $Path 'NOTICE') -Pattern 'Porta.Pty' -Quiet)) {
    $problems += 'NOTICE does not name Porta.Pty'
}

# Porta.Pty 2.x on Windows drives ConPTY out-of-band: conpty.dll beside the app, and the
# OpenConsole.exe host it launches in x64\ (staged by Porta.Pty.targets for a RID-specific
# publish). Without the host conpty.dll falls back to the in-box conhost SILENTLY, so the
# terminal still works and quietly loses what bundling it was for; without conpty.dll Porta
# does the same. Either way nothing fails, so it is checked here.
if ($Rid -like 'win-*') {
    foreach ($f in @('conpty.dll', 'x64/OpenConsole.exe')) {
        if (-not (Test-Path (Join-Path $Path $f))) { $problems += "missing $f (Porta.Pty's bundled ConPTY)" }
    }
} elseif ($Rid -like 'linux-*') {
    if (-not (Test-Path (Join-Path $Path 'libporta_pty.so'))) { $problems += 'missing libporta_pty.so (Porta.Pty native)' }
} elseif ($Rid -like 'osx-*') {
    if (-not (Test-Path (Join-Path $Path 'libporta_pty.dylib'))) { $problems += 'missing libporta_pty.dylib (Porta.Pty native)' }
}

# Native SQLite must ride along or db.connect degrades to CapabilityUnavailable on the
# remote with nothing explaining why.
foreach ($variant in @('linux-x64', 'linux-x64-fd')) {
    $files = $servers[$variant]
    if (-not $files) { continue }
    foreach ($lib in @('BeagleTerm.SessionServer.dll', 'libe_sqlite3.so', 'libporta_pty.so', 'Microsoft.Data.Sqlite.dll', 'NOTICE')) {
        if (-not $files.ContainsKey($lib)) { $problems += "session-server/$variant missing $lib" }
    }
    # Size: debugger-only files and non-English satellites stay out of what is pushed to hosts
    # (BeagleTerm.SessionServer.csproj TrimRemotePayload, Directory.Build.props).
    $debugOnly = @($files.Keys | Split-Path -Leaf | Where-Object { $_ -like '*.pdb' -or $_ -in @('libmscordaccore.so', 'libmscordbi.so', 'createdump') })
    if ($debugOnly.Count -gt 0) {
        $problems += "session-server/$variant carries debugger-only files: $(($debugOnly | Select-Object -First 5) -join ', ')"
    }
    $satellites = @($files.Keys | Where-Object { $_ -like '*.resources.dll' -and $_ -notmatch '(^|/)en(-[^/]*)?/[^/]*$' })
    if ($satellites.Count -gt 0) {
        $problems += "session-server/$variant carries non-English satellite assemblies ($($satellites.Count), e.g. $($satellites[0])): SatelliteResourceLanguages=en is not in effect"
    }
}

# PublishSingleFile breaks the PowerShell SDK (PSSnapInReader needs Assembly.Location).
# A bundled package shows up as an app dir with almost no DLLs.
$dllCount = (Get-ChildItem $Path -Filter *.dll -File -ErrorAction SilentlyContinue).Count
if ($dllCount -lt 20) {
    $problems += "only $dllCount top-level DLLs — looks single-file/bundled, which breaks the PowerShell SDK"
}

# Everything above asks "is the file there". None of it asks "does it run", and the two have
# come apart before: a present DLL beside the wrong deps.json, a complete PowerShell SDK that
# cannot find its own assemblies. So the packaged session server is actually started, twice:
# --version proves the host resolves a runtime and the assembly graph from the package alone;
# --run proves the PowerShell SDK boots from the package directory and executes a script — the
# first thing a local session does. Only possible when this machine can execute the package's
# RID; a cross-RID package says so instead of passing silently.
# A self-contained package (BEAGLE_SELF_CONTAINED, the Linux and macOS archives) carries the runtime, and
# LocalSessionBridge starts its daemon through the apphost, not `dotnet exec`: run it the same way.
$selfContained = @('libcoreclr.so', 'libcoreclr.dylib', 'coreclr.dll') | Where-Object { Test-Path (Join-Path $Path $_) }
$serverApphost = Join-Path $Path $(if ($Rid -like 'win-*') { 'BeagleTerm.SessionServer.exe' } else { 'BeagleTerm.SessionServer' })
if ($selfContained) {
    Write-Host "  self-contained: the package carries the .NET runtime"
    if (-not (Test-Path $serverApphost)) { $problems += "self-contained package has no $(Split-Path -Leaf $serverApphost) apphost: the local daemon could not start without dotnet" }
    $appConfigText = Get-Content (Join-Path $Path 'BeagleTerm.runtimeconfig.json') -Raw -ErrorAction SilentlyContinue
    if ($appConfigText -and $appConfigText -notmatch 'includedFrameworks') { $problems += 'the package carries libcoreclr but BeagleTerm.runtimeconfig.json is framework-dependent (mixed publish)' }
}

if ($ExpectSelfContained -and -not $selfContained) { $problems += 'the package carries no .NET runtime: the app would not start on a machine without .NET' }
if ($selfContained -and $Rid -like 'win-*') {
    # A build on another system never starts the package, so a hole in the runtime has to show here.
    $runtime = @('hostfxr.dll', 'hostpolicy.dll', 'System.Private.CoreLib.dll')
    if (Test-Path (Join-Path $Path 'beagle-web.runtimeconfig.json')) { $runtime += 'Microsoft.AspNetCore.dll' }
    foreach ($required in $runtime) {
        if (-not (Test-Path (Join-Path $Path $required))) { $problems += "missing $required (part of the .NET runtime the package carries)" }
    }
    # The host runs from a copy of ptyhost/ outside the package (PtyHostRouting.Install), so it needs a runtime there.
    foreach ($required in @('BeagleTerm.PtyHost.exe', 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'System.Private.CoreLib.dll', 'conpty.dll', 'x64/OpenConsole.exe')) {
        if (-not (Test-Path (Join-Path $Path "ptyhost/$required"))) { $problems += "missing ptyhost/$required (the PTY host could not start on a machine without .NET)" }
    }
    foreach ($config in @('ptyhost/BeagleTerm.PtyHost', 'BeagleTerm.SessionServer', 'beagle-web')) {
        $file = Join-Path $Path "$config.runtimeconfig.json"
        if ((Test-Path $file) -and (Get-Content $file -Raw) -notmatch 'includedFrameworks') { $problems += "$config.runtimeconfig.json asks for an installed .NET (mixed publish)" }
    }
}

function Invoke-PackagedServer([string[]]$ServerArgs, [int]$TimeoutSeconds) {
    if ($selfContained) {
        $psi = [System.Diagnostics.ProcessStartInfo]::new($serverApphost)
    } else {
        $psi = [System.Diagnostics.ProcessStartInfo]::new('dotnet')
        $psi.ArgumentList.Add('exec')
        $psi.ArgumentList.Add((Join-Path $Path 'BeagleTerm.SessionServer.dll'))
    }
    foreach ($a in $ServerArgs) { $psi.ArgumentList.Add($a) }
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    # What LocalSessionBridge sets for the real daemon: the SDK looks for its files under PSHOME.
    $psi.Environment['PSHOME'] = $Path
    $proc = [System.Diagnostics.Process]::Start($psi)
    $stdout = $proc.StandardOutput.ReadToEndAsync()
    $stderr = $proc.StandardError.ReadToEndAsync()
    if (-not $proc.WaitForExit($TimeoutSeconds * 1000)) {
        try { $proc.Kill($true) } catch { }
        return @{ ExitCode = $null; Out = ''; Err = "no exit within ${TimeoutSeconds}s" }
    }
    return @{ ExitCode = $proc.ExitCode; Out = $stdout.GetAwaiter().GetResult(); Err = $stderr.GetAwaiter().GetResult() }
}

$hostOs = if ($IsWindows) { 'win' } elseif ($IsMacOS) { 'osx' } else { 'linux' }
$hostArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$canRun = ($Rid -eq "$hostOs-$hostArch")
$smoke = 'skipped'
if ($SkipSmoke) {
    Write-Host 'Smoke run skipped (-SkipSmoke): artifacts checked, behaviour NOT exercised' -ForegroundColor Yellow
} elseif (-not $canRun) {
    Write-Host "Smoke run skipped: a $Rid package cannot execute on this $hostOs-$hostArch host; artifacts checked, behaviour NOT exercised" -ForegroundColor Yellow
} elseif (-not $selfContained -and -not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    $problems += 'cannot smoke-run the session server: dotnet is not on PATH'
} elseif (Test-Path (Join-Path $Path 'BeagleTerm.SessionServer.dll')) {
    $version = Invoke-PackagedServer @('--version') 60
    if ($version.ExitCode -ne 0 -or $version.Out -notmatch 'beagle-session-server') {
        $problems += "packaged session server does not start (--version: exit $($version.ExitCode)): $(($version.Err + $version.Out).Trim())"
    } else {
        $script = Join-Path ([System.IO.Path]::GetTempPath()) "beagle-verify-$([guid]::NewGuid().ToString('N')).ps1"
        try {
            # Computed, so the marker cannot appear by echoing the script's own text.
            Set-Content -Path $script -Value @("'beagle-smoke-' + (20 + 22)", "'bash-commands-from=' + (Get-Command Invoke-BashLs -ErrorAction SilentlyContinue).DLL")
            $run = Invoke-PackagedServer @('--run', $script) 180
            if ($run.ExitCode -ne 0 -or $run.Out -notmatch 'beagle-smoke-42') {
                $problems += "packaged session server cannot run PowerShell (--run: exit $($run.ExitCode)): $(($run.Err + $run.Out).Trim())"
            } elseif ($Rid -like 'win-*' -and -not $run.Out.Contains("bash-commands-from=$(Join-Path $Path 'psbash')", [StringComparison]::OrdinalIgnoreCase)) {
                # The files can be there and not used: a stamp from another ps-bash build, for one.
                $problems += "the bash commands do not come from the package's psbash folder: $($run.Out.Trim())"
            } else {
                $smoke = 'session server started and ran PowerShell'
            }
        } finally {
            Remove-Item $script -ErrorAction SilentlyContinue
        }
    }
}

# The PTY host starts on the runtime beside it: without arguments it says how it is used and exits with 2.
if (-not $SkipSmoke -and $canRun -and $selfContained -and $Rid -like 'win-*' -and (Test-Path (Join-Path $Path 'ptyhost/BeagleTerm.PtyHost.exe'))) {
    $said = (& (Join-Path $Path 'ptyhost/BeagleTerm.PtyHost.exe') 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 2 -or $said -notmatch 'usage: BeagleTerm\.PtyHost') { $problems += "packaged PTY host does not start (exit $LASTEXITCODE): $said" }
}

# The tool actually starts (a wrong-OS or truncated binary is present but dead).
if (-not $SkipSmoke -and $canRun -and (Test-Path $ctl)) {
    $ctlVersion = (& $ctl version 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $ctlVersion -notmatch '^\d+\.\d+\.\d+') {
        $problems += "packaged bctl does not run (version: exit $LASTEXITCODE): $ctlVersion"
    }
    # The shim must reach the same bctl: it prints that bctl's version.
    if (Test-Path $legacyCtl) {
        $shimVersion = (& $legacyCtl version 2>$null | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $shimVersion -ne $ctlVersion) {
            $problems += "packaged beaglectl shim does not run bctl (version: exit $LASTEXITCODE): '$shimVersion', bctl says '$ctlVersion'"
        }
    }
}

if ($problems) {
    Write-Host "Package verification FAILED for $Path" -ForegroundColor Red
    $problems | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    exit 1
}

Write-Host "Package verified: $Path ($dllCount top-level DLLs; smoke: $smoke)" -ForegroundColor Green
exit 0
