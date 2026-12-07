# Closes a running BeagleTerm GUI politely, and only then by force. Dot-sourced by install-windows.ps1
# (pwsh) and push-windows-apply.ps1 (Windows PowerShell 5.1), so it must run under both.
#
# Why not Process.CloseMainWindow(): it posts WM_CLOSE to the process's main window, which it finds
# with EnumWindows — and EnumWindows sees only the CALLER's desktop. `tman push-win` reaches Windows
# through WSL interop from an ssh login, which runs in session 0, while the GUI is on the user's
# desktop in session 1: from there MainWindowHandle is 0, CloseMainWindow() returns false without
# doing anything, and every deploy waited out its 15s and killed the window (measured on the tablet:
# `self session=0`, `gui session=1 hwnd=0`). A kill skips the GUI's shutdown, so the window's last
# state never reaches the store. No window message can cross that boundary at all.
#
# What can: the GUI's own exit request. AppControl (src/BeagleTerm/App/AppControl.cs) listens on a
# named event, `Local\BeagleTerm.<instance>.Exit` — the same one the tray's and the Jump List's Exit
# set — and answers it exactly like the window's close button. `Local\` is per session, but the same
# object is reachable from any of the user's sessions as `Session\<id>\BeagleTerm.<instance>.Exit`.
# So, per GUI process, in order:
#   1. its exit event (in its own session);
#   2. WM_CLOSE posted to its visible top-level windows — only possible from the same session, and
#      the route for a build too old to listen for the event;
#   3. a kill, after -TimeoutSec.
# Every close says which of these ended the process.

if (-not ('BeagleTermGuiClose.Native' -as [type])) {
    Add-Type -Namespace BeagleTermGuiClose -Name Native -MemberDefinition @'
        public delegate bool EnumWindowsProc(System.IntPtr hwnd, System.IntPtr lParam);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc cb, System.IntPtr lParam);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(System.IntPtr hwnd, out uint pid);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool IsWindowVisible(System.IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern System.IntPtr GetWindow(System.IntPtr hwnd, uint cmd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool PostMessage(System.IntPtr hwnd, uint msg, System.IntPtr w, System.IntPtr l);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        public static extern int GetClassName(System.IntPtr hwnd, System.Text.StringBuilder name, int max);

        // The visible, unowned top-level windows of one process on the caller's desktop: what a user
        // would call its windows. The GUI's hidden console and tray window are invisible and skipped.
        public static System.Collections.Generic.List<System.IntPtr> TopLevelWindows(uint pid)
        {
            var found = new System.Collections.Generic.List<System.IntPtr>();
            EnumWindows((h, _) => {
                uint owner;
                GetWindowThreadProcessId(h, out owner);
                if (owner == pid && IsWindowVisible(h) && GetWindow(h, 4 /* GW_OWNER */) == System.IntPtr.Zero)
                    found.Add(h);
                return true;
            }, System.IntPtr.Zero);
            return found;
        }

        public static string ClassOf(System.IntPtr hwnd)
        {
            var sb = new System.Text.StringBuilder(256);
            GetClassName(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }
'@
}

# The GUI processes running out of $AppDir (by path, so a dev build elsewhere is never touched).
# `BeagleTerm.exe --serve` is not a window: it runs the web host add-on hidden (a log-in entry, `beaglectl web
# start --at-login`), exits with it, and install-windows.ps1 stops and restarts it as part of the add-on.
function Get-BeagleTermGui([string]$AppDir) {
    $serve = @(Get-CimInstance Win32_Process -Filter "Name='BeagleTerm.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -match '(^|\s)--serve(\s|$)' } | ForEach-Object { [int]$_.ProcessId })
    @(Get-Process BeagleTerm -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($AppDir, [StringComparison]::OrdinalIgnoreCase) -and $serve -notcontains $_.Id })
}

# The name AppControl listens on, as seen from $FromSession. Mirrors AppControl.EventName /
# AppControl.SessionEventName — change them together.
function Get-BeagleTermExitEventName([string]$Instance, [int]$GuiSession, [int]$FromSession) {
    if ($GuiSession -eq $FromSession) { "Local\BeagleTerm.$Instance.Exit" }
    else { "Session\$GuiSession\BeagleTerm.$Instance.Exit" }
}

# Sets the exit event of the GUI's session. False when no GUI of $Instance listens there (the event
# exists only while one does), e.g. a build older than AppControl or another instance's GUI.
function Send-BeagleTermExitRequest([string]$Instance, [int]$GuiSession) {
    $self = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $name = Get-BeagleTermExitEventName $Instance $GuiSession $self
    $handle = $null
    try {
        if (-not [Threading.EventWaitHandle]::TryOpenExisting($name, [ref]$handle)) { return $false }
        return $handle.Set()
    } catch {
        return $false
    } finally {
        if ($handle) { $handle.Dispose() }
    }
}

# Posts WM_CLOSE to the process's visible top-level windows. Returns the classes it posted to; empty
# when the process has none on this desktop (another session's window is invisible from here).
function Send-BeagleTermWindowClose([Diagnostics.Process]$Process) {
    $posted = @()
    foreach ($h in [BeagleTermGuiClose.Native]::TopLevelWindows([uint32]$Process.Id)) {
        if ([BeagleTermGuiClose.Native]::PostMessage($h, 0x0010 <# WM_CLOSE #>, [IntPtr]::Zero, [IntPtr]::Zero)) {
            $posted += [BeagleTermGuiClose.Native]::ClassOf($h)
        }
    }
    , $posted
}

# Closes every GUI running from $AppDir: polite first (exit event, then WM_CLOSE), a kill after
# $TimeoutSec. Returns one record per process: Id, Session, How ('exit-event' | 'wm-close' | 'killed' |
# 'gone'), Seconds. Writes one line per process saying how it ended.
function Close-BeagleTermGui {
    param(
        [Parameter(Mandatory)][string]$AppDir,
        [string]$Instance = 'default',
        [int]$TimeoutSec = 15,
        [scriptblock]$Log = { param($m) Write-Host $m }
    )
    $results = @()
    $self = [Diagnostics.Process]::GetCurrentProcess().SessionId
    foreach ($p in Get-BeagleTermGui $AppDir) {
        $started = Get-Date
        $how = $null
        $asked = @()
        # Holding the Process object keeps its handle, so the kill below can never hit a reused pid.
        [void]$p.Handle

        if (Send-BeagleTermExitRequest $Instance $p.SessionId) { $asked += 'exit-event' }
        else {
            # A GUI caught moments after it started (a relaunch, met by the install's re-check) has no
            # exit event yet: the window makes it during startup, a second or so in. Give a young one
            # a few seconds to make it rather than killing a GUI that would have closed politely.
            $age = 999
            try { $age = ((Get-Date) - $p.StartTime).TotalSeconds } catch { }
            if ($age -lt 15) {
                $until = (Get-Date).AddSeconds(8)
                while (-not $p.HasExited -and (Get-Date) -lt $until) {
                    Start-Sleep -Milliseconds 500
                    if (Send-BeagleTermExitRequest $Instance $p.SessionId) { $asked += 'exit-event'; break }
                }
            }
        }
        if ($p.SessionId -eq $self) {
            $classes = Send-BeagleTermWindowClose $p
            if ($classes.Count -gt 0) { $asked += 'wm-close' ; & $Log "  pid $($p.Id): WM_CLOSE posted to $($classes -join ', ')" }
        }
        if ($asked.Count -eq 0) {
            & $Log "  pid $($p.Id) (session $($p.SessionId), this script session $self): no exit event for instance '$Instance' and no window reachable from here"
        }

        if ($asked.Count -gt 0) {
            # AppControl's event is auto-reset and shared by every GUI of the instance in that
            # session: one Set wakes one listener. Asking again every few seconds covers a second
            # window in the same session without leaving the event set for a GUI started later.
            $deadline = $started.AddSeconds($TimeoutSec)
            while (-not $p.WaitForExit(3000) -and (Get-Date) -lt $deadline) {
                if ($asked -contains 'exit-event') { [void](Send-BeagleTermExitRequest $Instance $p.SessionId) }
            }
            if ($p.HasExited) { $how = $asked[0] }
        }
        if (-not $how) {
            if ($p.HasExited) { $how = 'gone' }
            else {
                try { $p.Kill() } catch { }
                [void]$p.WaitForExit(10000)
                $how = 'killed'
            }
        }
        $secs = [Math]::Round(((Get-Date) - $started).TotalSeconds, 1)
        $verb = switch ($how) {
            'exit-event' { "closed politely (exit event, session $($p.SessionId))" }
            'wm-close'   { 'closed politely (WM_CLOSE)' }
            'gone'       { 'exited on its own' }
            default      { "KILLED: it did not answer a polite close ($(if ($asked) { "$($asked -join ', ') for ${TimeoutSec}s" } else { 'none reachable' }))" }
        }
        & $Log "BeagleTerm pid $($p.Id) $verb after ${secs}s"
        $results += [pscustomobject]@{ Id = $p.Id; Session = $p.SessionId; How = $how; Seconds = $secs }
    }
    , $results
}
