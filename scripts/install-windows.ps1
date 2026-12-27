# Install the published Windows app.
#
#   tman publish-win      # produces publish/win-x64
#   tman install-win      # this script
#
# scripts/push-windows.sh (from another machine, or inside this one's WSL: scripts/deploy.sh windows) installs
# through this script too. It writes:
#   %USERPROFILE%\.local\opt\beagle-term\   application directory
#   %USERPROFILE%\.local\bin\beagle-term.cmd  launcher on PATH
# plus a Start Menu shortcut.
#
# The app is NOT single-file on purpose: the PowerShell SDK's PSSnapInReader needs
# Assembly.Location, which a bundled app does not provide (AGENTS.md § PowerShell).

param(
    [string]$Source,
    [switch]$NoShortcut,
    # Skip scripts/verify-package.ps1 on the staged copy. For installer tests that use stand-in
    # packages; a real install should always verify.
    [switch]$SkipVerify,
    # Close a running GUI instead of refusing (push-windows-apply.ps1). It is closed AFTER staging,
    # right before the swap, and again if one has been started by the time the swap runs: staging
    # and verification take ~15s, and a GUI relaunched in that window (twice on the tablet, 4-17s
    # after the close) used to make this script refuse and the deploy roll back.
    [switch]$CloseGui,
    # How many times a GUI that keeps reappearing is closed before giving up (exit 3).
    [int]$GuiCloseAttempts = 5,
    # The GUI's instance (BEAGLETERM_INSTANCE), which names the exit event a polite close sets.
    [string]$Instance = 'default',
    # Stage -Source as hard links instead of copies (push-windows-apply.ps1, for the .incoming folder rsync
    # fills: rsync replaces a changed file rather than writing into it). Never for a build output, which a
    # later build may write in place, into the installed app too. Falls back to copying.
    [switch]$LinkSource,
    # Installer tests only: a script run immediately before each attempt to retire the current
    # install, so a test can start a GUI exactly where a relaunch would land (a relaunch timed by the
    # test itself raced the swap and lost on a fast box).
    [string]$BeforeSwapHook,
    # Installer tests only: a script run after each file the in-place fallback writes, with the file's path relative to
    # the install directory as its argument. Throwing from it fails the replacement at that file, so a test can prove the
    # rollback puts every touched file back.
    [string]$InPlaceFileHook,
    # How long a web host add-on is given to stop after its exit event before it is killed.
    [int]$WebStopTimeoutSec = 10,
    # Where the web hosts this install stopped are recorded (the `BeagleTerm.exe --serve` arguments that start each
    # again). The install never starts one itself. Default: web-restart.json in the install directory, which the window
    # reads once its local session server is up (WebHostRestart). push-windows-apply.ps1 names its own file and starts
    # them itself, in the user's session, after the window it relaunched has its daemon.
    [string]$WebLaunchesFile,
    # Stop the running session daemons before the swap, as installs did before live upgrade, instead of
    # swapping first and having the NEW build take their terminals over (docs/design/live-upgrade.md §10.5).
    [switch]$NoLiveUpgrade,
    # How long a kept daemon that handed its terminals over is given to exit before it is reported as left running.
    [int]$LiveUpgradeExitWaitSec = 15,
    # What the caller saw installed when it decided to go on: a commit, `none`, `unmarked` or `unreadable`
    # (scripts/push-windows-commit.sh). Anything else installed by the time of the swap, and nothing is replaced: a
    # push's lock ends with the push, while the install it started here can go on and finish later.
    [string]$ExpectInstalled,
    # The mark the caller wrote into -Source (its `push-mark` file), different for every push. A push replaces the
    # package folder under its own lock, which an install that outlived its push does not have: a package with another
    # mark, or none, by the time it is staged was being replaced meanwhile, and what was staged may be a mix of two
    # builds. Not the commit: two builds with uncommitted changes can name the same one.
    [string]$ExpectSource,
    # Installer tests only: a script run once the package is staged and before the staged copy is checked, so a test can
    # replace the package at the point where the next push would.
    [string]$AfterStageHook,
    # How long another install of the same directory is waited for.
    [int]$InstallLockWaitSec = 300
)

$ErrorActionPreference = 'Stop'

# Exit code for "refused because the GUI is running": the one failure a caller can fix by closing it
# and running this again, so it is told apart from every other failure (exit 1).
$ExitGuiRunning = 3

. (Join-Path $PSScriptRoot 'windows-gui-close.ps1')
. (Join-Path $PSScriptRoot 'windows-appdir-processes.ps1')

$repo = Split-Path $PSScriptRoot -Parent
if (-not $Source) { $Source = Join-Path $repo 'publish\win-x64' }

$exe = Join-Path $Source 'BeagleTerm.exe'
if (-not (Test-Path $exe)) {
    Write-Error "No published app at $Source (missing BeagleTerm.exe). Run 'tman publish-win' first."
}

# wwwroot is the frontend; without it the window opens to nothing. A publish done with
# -p:SkipFrontend=true produces exactly that, so fail loudly rather than install a shell.
$wwwroot = Join-Path $Source 'wwwroot'
if (-not (Test-Path (Join-Path $wwwroot 'index.html'))) {
    Write-Error "$Source has no wwwroot/index.html — the frontend was not built. Re-publish without -p:SkipFrontend=true."
}

$appDir = Join-Path $env:USERPROFILE '.local\opt\beagle-term'
$binDir = Join-Path $env:USERPROFILE '.local\bin'

# Anything still running out of the install directory holds its DLLs open, and Windows
# fails the copy partway through — leaving a half-written app dir.
#
# EVERY process running from it counts (windows-appdir-processes.ps1), and they need different treatment:
#
#   the GUI      — the user's call to close; refuse and say so (exit 3). A deploy that has
#                  already closed it passes -CloseGui, and it is closed again before the swap.
#   the web host — the optional add-on (beagle-web, `bctl web start`) runs from here too and
#                  outlives every window. Its command line is recorded, it is asked to stop through
#                  its exit event, and it is NOT started again here: it is recorded for whoever starts
#                  it in the user's desktop session once the window's daemon is up (see -WebLaunchesFile).
#                  Started here it ran in this script's session and with its token — session 0 and
#                  elevated over ssh — and started a daemon there that locked the window out.
#   the daemon   — the local SessionServer deliberately outlives the GUI (tmux model), so
#                  it is still holding the directory long after the window is gone. Reaping
#                  it is the installer's job, not the user's. It also runs as `dotnet exec
#                  <dll>`, so its process NAME and PATH are dotnet.exe — matched on the command line.
#   anything else under the directory — killed: the next add-on must not be able to block an install.
function Get-AppDirProcesses { Get-ProcessesUnderDir $appDir }

function Get-AppDirGui { @(Get-AppDirProcesses | Where-Object { (Get-AppDirRole $_) -eq 'gui' }) }

# The web hosts this install stopped, as `BeagleTerm.exe --serve` arguments (windows-appdir-processes.ps1). A record
# left by an earlier run that was refused or failed is carried over: it lives in the directory this run replaces.
$installRecord = Get-WebRestartRecordPath $appDir
$webRecord = if ($WebLaunchesFile) { $WebLaunchesFile } else { $installRecord }
$script:webLaunches = @() # read under the install lock, below
$script:webRecorded = $false

function Save-WebAddonLaunches($Processes) {
    foreach ($l in Get-WebAddonLaunches $Processes) {
        $serve = ConvertTo-WebServeArguments $l.CommandLine
        if (-not $serve) {
            Write-Warning "Web host add-on running as something this install cannot start again: $($l.CommandLine)"
            continue
        }
        if ($script:webLaunches -notcontains $serve) { $script:webLaunches += $serve }
        Write-Host "Web host add-on running: $($l.Name) (pid $($l.ProcessId)): $($l.CommandLine)" -ForegroundColor Gray
    }
}

# Records every web host this install stopped, once, whatever path the install leaves by (done, rolled back, refused
# for a GUI) — for the version now in the install directory. Starting them is NOT this script's job (see above).
function Save-WebRestartRecord {
    if ($script:webRecorded) { return }
    $script:webRecorded = $true
    if (-not $script:webLaunches) {
        if (-not $WebLaunchesFile) { Remove-Item -LiteralPath $installRecord -ErrorAction SilentlyContinue }
        return
    }
    if (-not (Test-Path -LiteralPath (Join-Path $appDir 'BeagleTerm.exe'))) {
        Write-Warning "Not recording the web host add-on: there is no BeagleTerm.exe in $appDir. Start it with 'bctl web start' once BeagleTerm is installed."
        return
    }
    $hasAddon = (Test-Path -LiteralPath (Join-Path $appDir 'beagle-web.exe')) -or (Test-Path -LiteralPath (Join-Path $appDir 'beagle-web.dll'))
    if (-not $hasAddon) {
        Write-Warning "Not recording the web host add-on: it is not in this version. Start it with 'bctl web start' once it is installed."
        if (-not $WebLaunchesFile) { Remove-Item -LiteralPath $installRecord -ErrorAction SilentlyContinue }
        return
    }
    try {
        Write-WebRestartRecord $webRecord $script:webLaunches
        # Carried over into the caller's file: the window must not ALSO find it and start the same host twice.
        if ($WebLaunchesFile) { Remove-Item -LiteralPath $installRecord -ErrorAction SilentlyContinue }
        $who = if ($WebLaunchesFile) { 'the deploy starts it in your desktop session' } else { 'BeagleTerm starts it' }
        foreach ($a in $script:webLaunches) {
            Write-Host "Web host add-on recorded; $who once BeagleTerm's session server is up: BeagleTerm.exe $a" -ForegroundColor Green
        }
    } catch {
        Write-Warning "Could not record the web host add-on ($($_.Exception.Message)). Start it again with 'bctl web start'."
    }
}

function Exit-GuiRunning([string]$Why) {
    Remove-Quietly $stageDir
    Save-WebRestartRecord
    [Console]::Error.WriteLine("ERROR: $Why")
    exit $ExitGuiRunning
}

# Without -CloseGui a running GUI is the user's to close: refuse before doing any work.
if (-not $CloseGui) {
    $gui = Get-AppDirGui
    if ($gui) {
        [Console]::Error.WriteLine("ERROR: BeagleTerm is running from $appDir (PID $($gui.ProcessId -join ', ')). Close it and re-run.")
        exit $ExitGuiRunning
    }
}

# The install is TRANSACTIONAL: the new package is copied in full to a sibling staging
# directory and checked BEFORE anything that is running or installed is touched, then swapped in
# by rename with the previous version kept until the swap lands. Clearing the install first and
# copying second meant a copy that failed halfway (a locked source file, a full disk) left the
# user with no working app at all.
$stageDir = "$appDir.new"
$oldDir   = "$appDir.old"

function Remove-Quietly([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# Ends the install with $Message, printed whole first: pwsh's error view wraps a long message into the console's width
# behind a source excerpt, and this is the line a deploy log is read for.
function Stop-Install([string]$Message) {
    Write-Host "ERROR: $Message" -ForegroundColor Red
    Write-Error $Message
}

# "<type>: <message> (0x<hresult>)" for the exception a .NET call threw, unwrapped from PowerShell's
# MethodInvocationException — the real reason, never a guess at it.
function Format-Exception($e) {
    if (-not $e) { return 'no exception was recorded' }
    while ($e -is [System.Management.Automation.MethodInvocationException] -and $e.InnerException) { $e = $e.InnerException }
    '{0}: {1} (0x{2:X8})' -f $e.GetType().FullName, $e.Message.Trim(), $e.HResult
}

# Relative paths of the files under $Root that something has open: each is opened with no sharing, which fails while
# any other handle with data access exists (a running image, a loaded DLL, a reader). Restart Manager cannot see
# what a process of another account holds; an exclusive open fails whoever holds it.
function Get-FilesInUse([string]$Root) {
    $busy = [System.Collections.Generic.List[string]]::new()
    foreach ($f in Get-ChildItem -LiteralPath $Root -Recurse -File -Force -ErrorAction SilentlyContinue) {
        $access = if ($f.IsReadOnly) { [System.IO.FileAccess]::Read } else { [System.IO.FileAccess]::ReadWrite }
        try { ([System.IO.File]::Open($f.FullName, [System.IO.FileMode]::Open, $access, [System.IO.FileShare]::None)).Dispose() }
        catch { $busy.Add($f.FullName.Substring($Root.Length).TrimStart('\')) }
    }
    , $busy.ToArray()
}

# Every file under $From as a hard link of the same name under $To (the same volume). New-Item -ItemType
# HardLink is a cmdlet per file; CreateHardLinkW links the package's 1,500 in under 2s.
function New-HardLinkTree([string]$From, [string]$To) {
    if (-not ('BeagleTerm.HardLink' -as [type])) {
        Add-Type -Namespace BeagleTerm -Name HardLink -MemberDefinition '[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool CreateHardLinkW(string name, string existing, System.IntPtr security);'
    }
    $root = (Resolve-Path -LiteralPath $From).Path.TrimEnd('\')
    foreach ($d in [System.IO.Directory]::EnumerateDirectories($root, '*', 'AllDirectories')) {
        [void][System.IO.Directory]::CreateDirectory($To + $d.Substring($root.Length))
    }
    foreach ($f in [System.IO.Directory]::EnumerateFiles($root, '*', 'AllDirectories')) {
        if (-not [BeagleTerm.HardLink]::CreateHardLinkW($To + $f.Substring($root.Length), $f, [System.IntPtr]::Zero)) {
            throw [System.ComponentModel.Win32Exception]::new([System.Runtime.InteropServices.Marshal]::GetLastWin32Error(), "hard link of $f")
        }
    }
}

# The in-place fallback's rollback directory: a sibling of the install directory (same volume, so every save is a
# rename), holding the files it replaced or removed under files\, a journal of every step taken BEFORE the step, and an
# in-progress marker removed only once the new version is verified. At most one exists: a finished one is deleted, and
# the next install deletes a stale one or, if it is still marked in progress (a run killed part-way), restores from it.
$rollbackPrefix = "$(Split-Path -Leaf $appDir).rollback-"

# Puts back every file a replacement recorded in $Rollback's journal, newest step first: an added file is deleted, a
# saved one moved back over whatever is there, a created directory removed if empty. Returns the problems; empty means
# the install directory is again exactly what it was, and the rollback directory has been removed.
function Restore-FromRollback([string]$Rollback, [string]$Target) {
    $problems = [System.Collections.Generic.List[string]]::new()
    $journal = Join-Path $Rollback 'journal.txt'
    $steps = if (Test-Path -LiteralPath $journal) { @(Get-Content -LiteralPath $journal) } else { @() }
    [array]::Reverse($steps)
    foreach ($line in $steps) {
        $kind, $rel = $line -split "`t", 2
        if (-not $rel) { continue }
        $dst = Join-Path $Target $rel
        try {
            switch ($kind) {
                'added' { if (Test-Path -LiteralPath $dst -PathType Leaf) { Remove-Item -LiteralPath $dst -Force } }
                'saved' {
                    $saved = Join-Path (Join-Path $Rollback 'files') $rel
                    # Missing: the step was journaled but never taken, so the original never left.
                    if (Test-Path -LiteralPath $saved -PathType Leaf) {
                        if (Test-Path -LiteralPath $dst -PathType Leaf) { Remove-Item -LiteralPath $dst -Force }
                        New-Item -ItemType Directory -Force -Path (Split-Path $dst) | Out-Null
                        [System.IO.File]::Move($saved, $dst)
                    }
                }
                'dir' {
                    if ((Test-Path -LiteralPath $dst -PathType Container) -and -not (Get-ChildItem -LiteralPath $dst -Force)) {
                        Remove-Item -LiteralPath $dst -Force
                    }
                }
            }
        } catch {
            $problems.Add("${rel}: $(Format-Exception $_.Exception)")
        }
    }
    if (-not $problems.Count) {
        Remove-Item -LiteralPath (Join-Path $Rollback 'in-progress') -Force -ErrorAction SilentlyContinue
        Remove-Quietly $Rollback
    }
    , $problems.ToArray()
}

# Rollback directories left by earlier runs: one still marked in progress is a replacement that was killed part-way,
# and the install directory is a mix of two versions until it is restored; any other is a finished one whose deletion
# failed, and goes. Throws if a mixed install cannot be restored: installing over it would make the mix the thing a
# later rollback returns to.
function Repair-RollbackDirectories {
    $parent = Split-Path $appDir
    if (-not (Test-Path -LiteralPath $parent)) { return }
    foreach ($d in Get-ChildItem -LiteralPath $parent -Directory -Force -Filter "$rollbackPrefix*") {
        if (Test-Path -LiteralPath (Join-Path $d.FullName 'in-progress')) {
            Write-Host "Restoring the files an interrupted in-place install replaced, from $($d.FullName)" -ForegroundColor Yellow
            $problems = Restore-FromRollback $d.FullName $appDir
            if ($problems) {
                throw "an interrupted in-place install left $appDir part-replaced, and $($problems.Count) file(s) could not be restored from $($d.FullName): $($problems -join '; ')"
            }
        } else {
            Write-Host "Removing a leftover rollback directory: $($d.FullName)" -ForegroundColor Gray
            Remove-Quietly $d.FullName
        }
    }
}

# Replaces the install directory's contents with $Stage's, file by file, when the directory itself cannot be moved
# aside. Every file it overwrites or removes is first moved into the rollback directory and every step journaled
# before it is taken; the result is checked (every file present at its staged size, nothing extra, and
# verify-package.ps1 unless -SkipVerify) before the old files are discarded. Any failure restores every touched file,
# so the version that was installed still works — what the directory swap guaranteed — and throws saying so.
function Install-InPlace([string]$Stage, [string]$Target) {
    $rollback = Join-Path (Split-Path $Target) ($rollbackPrefix + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Force -Path (Join-Path $rollback 'files') | Out-Null
    Set-Content -LiteralPath (Join-Path $rollback 'in-progress') -Value $Target
    $journal = Join-Path $rollback 'journal.txt'
    $step = { param($kind, $rel) [System.IO.File]::AppendAllText($journal, "$kind`t$rel`r`n") }

    $stageRoot = (Resolve-Path -LiteralPath $Stage).Path.TrimEnd('\')
    $targetRoot = (Resolve-Path -LiteralPath $Target).Path.TrimEnd('\')
    $relOf = { param($root, $full) $full.Substring($root.Length).TrimStart('\') }
    $staged = @{} # case-insensitive, as the file system is
    foreach ($f in Get-ChildItem -LiteralPath $stageRoot -Recurse -File -Force) { $staged[(& $relOf $stageRoot $f.FullName)] = $f.Length }

    $save = {
        param($rel)
        & $step 'saved' $rel
        $to = Join-Path (Join-Path $rollback 'files') $rel
        New-Item -ItemType Directory -Force -Path (Split-Path $to) | Out-Null
        [System.IO.File]::Move((Join-Path $targetRoot $rel), $to)
    }
    $ensureDir = {
        param($dir)
        $missing = @()
        while (-not (Test-Path -LiteralPath $dir)) { $missing = @($dir) + $missing; $dir = Split-Path $dir }
        foreach ($m in $missing) { & $step 'dir' (& $relOf $targetRoot $m); New-Item -ItemType Directory -Path $m | Out-Null }
    }

    try {
        # What the new version no longer has goes first, so nothing of the old version is left beside the new.
        foreach ($f in @(Get-ChildItem -LiteralPath $targetRoot -Recurse -File -Force)) {
            $rel = & $relOf $targetRoot $f.FullName
            if (-not $staged.ContainsKey($rel)) { & $save $rel }
        }
        foreach ($rel in @($staged.Keys | Sort-Object)) {
            $dst = Join-Path $targetRoot $rel
            & $ensureDir (Split-Path $dst)
            if (Test-Path -LiteralPath $dst -PathType Leaf) { & $save $rel } else { & $step 'added' $rel }
            [System.IO.File]::Move((Join-Path $stageRoot $rel), $dst)
            if ($InPlaceFileHook) { & $InPlaceFileHook $rel }
        }

        $wrong = @()
        $present = @(Get-ChildItem -LiteralPath $targetRoot -Recurse -File -Force)
        if ($present.Count -ne $staged.Count) { $wrong += "$($present.Count) files where the package has $($staged.Count)" }
        foreach ($rel in $staged.Keys) {
            $p = Join-Path $targetRoot $rel
            if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { $wrong += "missing $rel" }
            elseif ((Get-Item -LiteralPath $p -Force).Length -ne $staged[$rel]) { $wrong += "wrong size: $rel" }
        }
        if ($wrong) { throw "the replaced files do not match the package: $(($wrong | Select-Object -First 5) -join '; ')" }
        if (-not $SkipVerify) {
            & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'verify-package.ps1') -Path $targetRoot -SkipSmoke
            if ($LASTEXITCODE -ne 0) { throw "the replaced install failed verification (verify-package.ps1 exit $LASTEXITCODE)" }
        }
    } catch {
        $why = Format-Exception $_.Exception
        $problems = Restore-FromRollback $rollback $Target
        if ($problems) {
            throw "$why. Restoring the previous version also failed for $($problems.Count) file(s) ($($problems -join '; ')); they are kept in $rollback and the next install restores them before anything else"
        }
        throw "$why. Every file it touched was put back; the current version is untouched and still works"
    }

    # Verified: the old version's files have served their purpose. The marker goes first, so a deletion that fails
    # part-way leaves a plain leftover the next install removes, never a "restore me" over the new version.
    Remove-Item -LiteralPath (Join-Path $rollback 'in-progress') -Force
    Remove-Quietly $rollback
    if (Test-Path -LiteralPath $rollback) { Write-Warning "Could not remove $rollback; the next install removes it." }
    # Directories only the old version had, now empty (the staged tree still has every directory the new one has).
    Get-ChildItem -LiteralPath $targetRoot -Recurse -Directory -Force | Sort-Object { $_.FullName.Length } -Descending |
        Where-Object { -not (Test-Path -LiteralPath (Join-Path $stageRoot (& $relOf $targetRoot $_.FullName))) } |
        Where-Object { -not (Get-ChildItem -LiteralPath $_.FullName -Force) } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
}

# One install of a directory at a time, whoever started it: two share .new, .old and the rollback directory. A file held
# open, because it works across sessions and tokens (ssh and the user's desktop) and ends with the process however that ends.
$script:installLock = $null
function Enter-InstallLock {
    New-Item -ItemType Directory -Force -Path (Split-Path $appDir) | Out-Null
    $deadline = (Get-Date).AddSeconds($InstallLockWaitSec)
    $said = $false
    while ($true) {
        try {
            $script:installLock = [System.IO.File]::Open("$appDir.install-lock", 'OpenOrCreate', 'ReadWrite', 'None')
            return
        } catch [System.IO.IOException] {
            if ((Get-Date) -ge $deadline) {
                Stop-Install "Another install of $appDir is still running after ${InstallLockWaitSec}s; nothing was touched."
            }
            if (-not $said) { Write-Host "Waiting for another install of $appDir to finish" -ForegroundColor Yellow; $said = $true }
            # One this same process gave up on (run again in one session) lets go once it is collected.
            [GC]::Collect(); [GC]::WaitForPendingFinalizers()
            Start-Sleep -Milliseconds 500
        }
    }
}

# The build in a directory, in -ExpectInstalled's words; scripts/push-windows-commit.sh reads the same from the other side.
function Get-BuildCommit([string]$Dir) {
    if (-not (Test-Path -LiteralPath $Dir)) { return 'none' }
    $file = Join-Path $Dir 'build-commit'
    if (-not (Test-Path -LiteralPath $file)) { return 'unmarked' }
    $line = "$(Get-Content -LiteralPath $file -TotalCount 1)" -replace ' changed$', ''
    if ($line -cmatch '^[0-9a-f]{40}$') { $line } else { 'unreadable' }
}

# The mark of the push that filled a directory (-ExpectSource), or `none`.
function Get-PushMark([string]$Dir) {
    $file = Join-Path $Dir 'push-mark'
    if (-not (Test-Path -LiteralPath $file)) { return 'none' }
    "$(Get-Content -LiteralPath $file -TotalCount 1)"
}

Enter-InstallLock

# An earlier run killed between its two renames leaves no install and a complete .old: put it back
# before doing anything else, or this run would treat the machine as a first install.
if (-not (Test-Path -LiteralPath $appDir) -and (Test-Path -LiteralPath $oldDir)) {
    Write-Host "Restoring the previous install left by an interrupted upgrade" -ForegroundColor Yellow
    [System.IO.Directory]::Move($oldDir, $appDir)
}

# Only now: an install this one waited for may have left a record, and so may the one just put back.
$script:webLaunches = @(@(Read-WebRestartRecord $installRecord) + @(Read-WebRestartRecord $WebLaunchesFile) | Select-Object -Unique)

Write-Host "Staging $Source -> $stageDir" -ForegroundColor Cyan
Remove-Quietly $stageDir
try {
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
    $linked = $false
    if ($LinkSource) {
        try {
            New-HardLinkTree -From $Source -To $stageDir
            $linked = $true
        } catch {
            Write-Host "Could not hard link the package ($(Format-Exception $_.Exception)); copying it" -ForegroundColor Yellow
            Remove-Quietly $stageDir
            New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
        }
    }
    if (-not $linked) { Copy-Item -Path (Join-Path $Source '*') -Destination $stageDir -Recurse -Force }
    Get-ChildItem -Path $stageDir -Filter '*.pdb' -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue
    if ($AfterStageHook) { & $AfterStageHook }

    # A copy that returned without throwing is not proof it is complete: compare every source file
    # (pdbs excepted - stripped above) to what landed.
    $srcRoot = (Resolve-Path -LiteralPath $Source).Path.TrimEnd('\')
    foreach ($f in Get-ChildItem -LiteralPath $srcRoot -Recurse -File -Force | Where-Object { $_.Extension -ne '.pdb' }) {
        $rel = $f.FullName.Substring($srcRoot.Length).TrimStart('\')
        $copied = Join-Path $stageDir $rel
        if (-not (Test-Path -LiteralPath $copied) -or (Get-Item -LiteralPath $copied).Length -ne $f.Length) {
            throw "staged copy is incomplete: $rel"
        }
    }

    if (-not $SkipVerify) {
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'verify-package.ps1') -Path $stageDir -SkipSmoke
        if ($LASTEXITCODE -ne 0) { throw "the staged package failed verification (verify-package.ps1 exit $LASTEXITCODE)" }
    }

    # Last: push-windows.sh takes the mark away before it changes the folder and writes its own at the end. The staged
    # mark says which push the copy began with, the source's that no other push has touched the folder since.
    if ($ExpectSource) {
        foreach ($dir in $stageDir, $Source) {
            $mark = Get-PushMark $dir
            if ($mark -cne $ExpectSource) { throw "the package was replaced while it was staged: push mark $mark in $dir, where $ExpectSource was" }
        }
    }
    # It describes the folder it was pushed to, not the installed app. The source keeps its own for a retry.
    $stagedMark = Join-Path $stageDir 'push-mark'
    if (Test-Path -LiteralPath $stagedMark) { Remove-Item -LiteralPath $stagedMark -Force }
}
catch {
    Remove-Quietly $stageDir
    Write-Error "Install aborted before touching the current version: $($_.Exception.Message)"
}

# Ends everything running out of the install directory: the web host add-on (its command line recorded
# first, so it can be started again), the GUI (closed politely through windows-gui-close.ps1 with
# -CloseGui; without it the install refuses — before the add-on is touched), the daemons, then whatever
# else runs from here. Called right before the swap, and again whenever the swap is refused, because a GUI
# can be started at any moment — and a GUI started now also starts a daemon of its own from this directory.
#
# While $script:keepDaemons holds (the default; -NoLiveUpgrade clears it), the session daemons are LEFT running:
# the swap is tried with them up, and after it the new build's --stop-local --live-first asks each to hand its
# terminals to the new build (Complete-LiveUpgrade). A swap the running daemons refuse clears it, and the next stop
# ends the daemons under the directory as before; the server-image daemons stay kept (they cannot hold it).
$script:keepDaemons = -not $NoLiveUpgrade
$script:keptDaemons = @()
# Said again at the end of the install, where it is read: a second daemon nothing can reach (Complete-LiveUpgrade).
$script:unreachableDaemons = @()
function Stop-AppDirProcesses {
    $gui = Get-AppDirGui
    if ($gui -and -not $CloseGui) {
        Exit-GuiRunning "BeagleTerm was started from $appDir during the install (PID $($gui.ProcessId -join ', ')). Close it and re-run; the current version is untouched."
    }

    $all = Get-AppDirProcesses
    Save-WebAddonLaunches $all
    $web = @($all | Where-Object { (Get-AppDirRole $_) -in 'web', 'web-launcher' })
    if ($web) {
        Write-Host "Stopping the web host add-on: $(Format-ProcessList $web)" -ForegroundColor Yellow
        Stop-WebAddon -Processes $web -TimeoutSec $WebStopTimeoutSec -Log { param($m) Write-Host $m }
    }

    if ($gui) {
        Write-Host "Closing BeagleTerm (pid $($gui.ProcessId -join ', '))" -ForegroundColor Yellow
        [void](Close-BeagleTermGui -AppDir $appDir -Instance $Instance -Log { param($m) Write-Host "  $m" })
    }

    $procs = @(Get-AppDirProcesses | Where-Object { (Get-AppDirRole $_) -ne 'gui' })
    # The daemons the window started from the install's server images (ServerImage.cs) are not under $appDir, and do
    # not hold it: they are the ones a live upgrade keeps. A daemon still under $appDir (started by an older build)
    # holds it, so the swap is refused with it running and falls back to stopping it.
    #
    # Which daemons are kept for the live upgrade: all of them while $script:keepDaemons holds; once a swap has been
    # refused with daemons running (one under $appDir holds it), still every image daemon — it cannot be what holds the
    # directory, and stopping it would end its terminals for nothing; none at all with -NoLiveUpgrade.
    $ids = @($procs | ForEach-Object { [int]$_.ProcessId })
    $imageDaemons = @(Get-ImageDaemons $appDir | Where-Object { $ids -notcontains [int]$_.ProcessId })
    if ($script:keepDaemons) {
        $script:keptDaemons = @(@($procs | Where-Object { (Get-AppDirRole $_) -eq 'daemon' }) + $imageDaemons)
        $procs = @($procs | Where-Object { (Get-AppDirRole $_) -ne 'daemon' })
    }
    elseif (-not $NoLiveUpgrade) { $script:keptDaemons = $imageDaemons }
    else {
        $script:keptDaemons = @()
        $procs = @($procs) + $imageDaemons
    }
    if ($script:keptDaemons) {
        Write-Host "Leaving $($script:keptDaemons.Count) session daemon(s) running for a live upgrade: $(Format-ProcessList $script:keptDaemons)" -ForegroundColor Cyan
    }
    if (-not $procs) { return }
    Write-Host "Stopping $($procs.Count) process(es) running from ${appDir}: $(Format-ProcessList $procs). Work running in their sessions ends; saved layouts and transcripts are kept." -ForegroundColor Yellow
    # Graceful first: --stop-local asks each daemon to shut itself down over its own socket
    # (server.shutdown), so it saves state and tells any attached GUI before going. Fall back to
    # a kill if it does not go. --all-instances is needed only to LOOK in every namespace (a daemon
    # of this install may live in any instance's); --only-pids is what bounds the stop to the
    # processes found above, so a dev/E2E/other-root daemon with live work is never touched.
    $daemons = @($procs | Where-Object { (Get-AppDirRole $_) -eq 'daemon' })
    $dll = Join-Path $appDir 'BeagleTerm.SessionServer.dll'
    if ($daemons -and (Test-Path $dll)) {
        $pidList = @($daemons | ForEach-Object { $_.ProcessId })
        Invoke-DirServer $appDir @('--stop-local', '--all-instances', '--only-pids', ($pidList -join ',')) | ForEach-Object { Write-Host "  $_" -ForegroundColor Gray }
        Start-Sleep -Seconds 2
    }
    foreach ($d in $procs) {
        # Identity is re-checked before the kill: the pid may have been reused in the meantime.
        $live = Get-CimInstance Win32_Process -Filter "ProcessId=$($d.ProcessId)" -ErrorAction SilentlyContinue
        if ($live -and $live.CreationDate -eq $d.CreationDate -and ((Test-UnderDir $live $appDir) -or (Test-ImageDaemonOf $live $appDir))) {
            Write-Host "  killing $($d.Name) (pid $($d.ProcessId))" -ForegroundColor Gray
            Stop-Process -Id $d.ProcessId -Force -ErrorAction SilentlyContinue
        }
    }
    Start-Sleep -Seconds 2
}

# After a swap made with the daemons running (from the install's server images, which the swap does not touch). The
# NEW build asks each to hand its terminals over (--live-first; the successor is the new build, started from ITS
# server image, never from $appDir or $oldDir); one that cannot (it predates live upgrade, or its terminals are not
# in the PTY host) is stopped gracefully by the same command, its cut-off work recorded in the shutdown ledger.
#
# A kept daemon that is still running afterwards is LEFT running, never killed. It runs from a server image, so it holds
# nothing this install replaces, and it holds the user's terminals and agents: killing it is the one outcome a live
# upgrade exists to prevent. This used to kill "whichever still runs" after 15s, and on the tablet (2026-12-09) the
# command had not found the daemon at all ("No running local session daemon" — its discovery entry did not name it), so
# the install killed the very daemon it had kept for the upgrade, with every terminal in it. Left running, the new
# window attaches to it and offers to replace it (OlderServerAttached); a stop the command DID ask for already ends in
# a kill of its own when the daemon does not go (LocalServerDiscovery.Stop). Only a daemon NOT from a server image (an
# older build's, running out of the retired directory, which it would pin against every later install) is still killed.
function Complete-LiveUpgrade {
    $kept = @($script:keptDaemons)
    if (-not $kept) { return }
    $script:keptDaemons = @()
    $newDll = Join-Path $appDir 'BeagleTerm.SessionServer.dll'
    $pidList = @($kept | ForEach-Object { $_.ProcessId })
    # A daemon whose socket another daemon serves (BEAGLE_UNREACHABLE): two daemons for one instance. Nothing sent to the
    # socket reaches it, so it was neither upgraded nor asked to stop, and "Replace now" in the window cannot reach it either.
    $unreachable = @{}
    if (Test-Path -LiteralPath $newDll) {
        Write-Host "Handing the running sessions to the new version: $(Format-ProcessList $kept)" -ForegroundColor Cyan
        Invoke-DirServer $appDir @('--stop-local', '--all-instances', '--live-first', '--only-pids', ($pidList -join ',')) | ForEach-Object {
            if ("$_" -match '^BEAGLE_UNREACHABLE pid=(\d+) servedBy=(\d+)') { $unreachable[[int]$Matches[1]] = [int]$Matches[2] }
            Write-Host "  $_" -ForegroundColor Gray
        }
    }
    # The same process, by pid and start time: a pid alone may have been reused by the time it is looked at again.
    $stillRunning = {
        param($d)
        $live = Get-CimInstance Win32_Process -Filter "ProcessId=$($d.ProcessId)" -ErrorAction SilentlyContinue
        if ($live -and $live.CreationDate -eq $d.CreationDate -and (Get-AppDirRole $live) -eq 'daemon') { $live }
    }
    # A donor that handed over exits on its own once its successor serves (bounded by the donor itself); give it that.
    $deadline = (Get-Date).AddSeconds($LiveUpgradeExitWaitSec)
    while ((Get-Date) -lt $deadline -and @($kept | Where-Object { & $stillRunning $_ })) { Start-Sleep -Milliseconds 500 }
    foreach ($d in $kept) {
        $live = & $stillRunning $d
        if (-not $live) { continue }
        if (-not (Test-ImageDaemonOf $live $appDir)) {
            # Not from a server image: an older build's daemon running out of the retired directory, which it pins
            # against this install's cleanup and every later swap. Stopped as before.
            Write-Host "  killing $($d.Name) (pid $($d.ProcessId)): it neither handed over nor stopped, and it runs from the retired install" -ForegroundColor Gray
            Stop-Process -Id $d.ProcessId -Force -ErrorAction SilentlyContinue
        }
        elseif ($unreachable.ContainsKey([int]$d.ProcessId)) {
            $msg = "Session daemon $($d.Name) (pid $($d.ProcessId)) is a SECOND daemon for this instance: pid " +
                "$($unreachable[[int]$d.ProcessId]) serves its socket, so nothing reaches it (no upgrade, no stop, no 'Replace now'). " +
                "It was left running because it may hold terminals. To retire it: Stop-Process -Id $($d.ProcessId). Its terminals " +
                "stay in the PTY host and the serving session server takes them over."
            Write-Warning $msg
            $script:unreachableDaemons += $msg
        }
        else {
            Write-Host ("  Left the session daemon $($d.Name) (pid $($d.ProcessId)) running on the previous version: it " +
                "was neither handed to the new version nor stopped, and stopping it here would end the terminals and agents " +
                "in it. BeagleTerm offers to replace it when it next connects ('Replace now').") -ForegroundColor Yellow
        }
    }
}

# From the first stop on, every way out of this script records the web host add-on for a restart (Save-WebRestartRecord
# runs once): in the new version after a swap, in the old one after a refusal or a rollback.
try {
Stop-AppDirProcesses

Write-Host "Installing to $appDir" -ForegroundColor Cyan
# Activate by rename. Immediately before each attempt, a GUI started from the directory since the
# stop above (a relaunched window; twice on the tablet, 4-17s after the close) is closed again, up to
# $GuiCloseAttempts times. That is checked, never inferred from the rename: a directory holding a
# running exe can still be renamed when nothing has it as its working directory, and the swap would
# then leave the old GUI running out of the retired copy.
# The old directory can also be refused while something still holds a handle inside it (a
# just-stopped daemon lingers briefly): retry a few times, then give up with the current version
# intact. Nothing has been deleted at this point, so failure here costs nothing.
Remove-Quietly $oldDir
# Before anything is moved: an earlier in-place replacement killed part-way is restored first, and a finished one's
# leftover rollback directory removed (at most one exists, and only while an install runs).
try { Repair-RollbackDirectories } catch { Stop-Install "Install stopped before replacing anything: $($_.Exception.Message)" }
# After the two restores (.old above, the rollback directory here): only now is it certain what this install replaces.
if ($ExpectInstalled) {
    $installedNow = Get-BuildCommit $appDir
    if ($installedNow -cne $ExpectInstalled) {
        Remove-Quietly $stageDir
        Stop-Install "Another build was installed meanwhile: $installedNow, where $ExpectInstalled was. Nothing was replaced; push again."
    }
}
$activateError = $null
$retired = -not (Test-Path -LiteralPath $appDir)
$guiCloses = 0
$plainRetries = 0
$moveError = $null
while (-not $retired) {
    if ($BeforeSwapHook) { & $BeforeSwapHook }
    if (Get-AppDirGui) {
        if (-not $CloseGui) { Stop-AppDirProcesses } # refuses with exit 3
        if (++$guiCloses -gt $GuiCloseAttempts) {
            Exit-GuiRunning "BeagleTerm kept being started from $appDir ($GuiCloseAttempts closes during this install). The current version is untouched and still works; re-run when it stays closed."
        }
        Write-Host "BeagleTerm was started again during the install; closing it (attempt $guiCloses of $GuiCloseAttempts)" -ForegroundColor Yellow
        Stop-AppDirProcesses
        continue # look again before swapping
    }
    try { [System.IO.Directory]::Move($appDir, $oldDir); $retired = $true; break }
    catch { $moveError = $_.Exception }
    $running = Get-AppDirProcesses
    if ($script:keepDaemons -and @($running | Where-Object { (Get-AppDirRole $_) -eq 'daemon' })) {
        # The running daemons are what holds it (one whose working directory is inside, from an older GUI that
        # started it there): stop them as installs always did, and try again. Not counted as a retry.
        Write-Host "The directory cannot be moved with the session daemons running ($(Format-Exception $moveError)); stopping them instead of upgrading them live" -ForegroundColor Yellow
        $script:keepDaemons = $false
        Stop-AppDirProcesses
        continue
    }
    if (++$plainRetries -ge 5) { break }
    elseif ($running) { Stop-AppDirProcesses }
    else { Start-Sleep -Seconds 2 }
}
if ($retired) {
    try {
        [System.IO.Directory]::Move($stageDir, $appDir)
    }
    catch {
        $activateError = Format-Exception $_.Exception
        # Put the working version back before reporting; the staged copy stays for inspection.
        if (Test-Path -LiteralPath $oldDir) { [System.IO.Directory]::Move($oldDir, $appDir) }
        Write-Error "Activation failed ($activateError). Rolled back to the previous version."
    }
    if (-not $activateError) { Complete-LiveUpgrade }
    # The swap landed; the previous version has served its purpose. Failing to delete it is harmless
    # (the next run clears it), so it is not an error.
    Remove-Quietly $oldDir
    Write-Host "Installed by swapping the directory" -ForegroundColor Green
}
else {
    # The directory could not be moved aside. Measured on a tablet, four deploys in a row: with every process of the
    # install's tree stopped, the top-level move was refused for 10+ s while every subdirectory could be renamed, no
    # file had a holder (Restart Manager, handle64), and wsl --shutdown changed nothing — a handle on the directory
    # ITSELF, held by something this account cannot see (Defender, the indexer, a SYSTEM service). That blocks the
    # rename and nothing inside, so when no file is in use the files are replaced in place instead, with a rollback.
    $moveWhy = Format-Exception $moveError
    Write-Host "Could not move $appDir aside: $moveWhy" -ForegroundColor Yellow
    $holders = @(Get-AppDirProcesses)
    if ($holders) {
        Remove-Quietly $stageDir
        Stop-Install "Could not replace ${appDir} ($moveWhy): still running from it: $(Format-ProcessList $holders). The current version is untouched and still works. Close anything running from it (or run 'tman stop-daemon') and re-run."
    }
    $busy = @(Get-FilesInUse $appDir)
    if ($busy) {
        Remove-Quietly $stageDir
        Stop-Install "Could not replace ${appDir} ($moveWhy), and $($busy.Count) file(s) in it are open in another process ($(($busy | Select-Object -First 5) -join ', ')). The current version is untouched and still works; re-run once whatever holds them has let go."
    }
    Write-Host "No file in it is in use: replacing files in place (the directory itself is held by a process this account cannot see)" -ForegroundColor Yellow
    try {
        Install-InPlace $stageDir $appDir
    }
    catch {
        Remove-Quietly $stageDir
        Stop-Install "Could not replace ${appDir}: moving it aside failed ($moveWhy), and replacing its files in place failed: $($_.Exception.Message)."
    }
    Remove-Quietly $stageDir
    # The kept daemons run from the install's server images, not from $appDir, so an in-place replace leaves them
    # exactly as a swap does, and they are handed over the same way. Without this, every install that fell back to
    # replacing in place (every tablet deploy) left the old daemon serving and the new window attached to it.
    Complete-LiveUpgrade
    Write-Host "Installed by replacing files in place: the directory itself is held by a process this account cannot see ($moveWhy)" -ForegroundColor Green
}
}
finally {
    Save-WebRestartRecord
}

# Launcher on PATH
New-Item -ItemType Directory -Force -Path $binDir | Out-Null
Remove-Item (Join-Path $binDir 'beagle-term.exe') -Force -ErrorAction SilentlyContinue
$installedExe = Join-Path $appDir 'BeagleTerm.exe'
"@`"$installedExe`" %*" | Set-Content -Path (Join-Path $binDir 'beagle-term.cmd') -Encoding ASCII

if (-not $NoShortcut) {
    $startMenu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
    New-Item -ItemType Directory -Force -Path $startMenu | Out-Null
    $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path $startMenu 'BeagleTerm.lnk'))
    $shortcut.TargetPath = $installedExe
    # Never the install directory: every child of the window (shells, tman, ssh, the WebView) inherits its working
    # directory, and a working directory inside the install pins it against the next install's swap.
    $shortcut.WorkingDirectory = $env:USERPROFILE
    $shortcut.Description = 'BeagleTerm'
    $shortcut.Save()
    Write-Host "Start Menu: $startMenu\BeagleTerm.lnk" -ForegroundColor Gray
}

$size = '{0:N0} MB' -f ((Get-ChildItem $appDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB)
Write-Host "Installed  $appDir ($size)" -ForegroundColor Green
Write-Host "Launcher   $binDir\beagle-term.cmd" -ForegroundColor Green

foreach ($m in $script:unreachableDaemons) { Write-Warning $m }
$script:installLock.Dispose()

$onPath = ($env:PATH -split ';') -contains $binDir
if (-not $onPath) {
    Write-Host ""
    Write-Host "NOTE: $binDir is not on PATH. To add it for your user:" -ForegroundColor Yellow
    Write-Host "  [Environment]::SetEnvironmentVariable('PATH', [Environment]::GetEnvironmentVariable('PATH','User') + ';$binDir', 'User')" -ForegroundColor Yellow
}
