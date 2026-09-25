<#
.SYNOPSIS
  Supervise the WorkTrack MCP daemon that backs the /worktrack loop.

.DESCRIPTION
  The `WorkTrack.Mcp.exe` binary is a thin stdio->HTTP shim that proxies MCP to a
  background daemon holding the SQLite task DB. Two failure modes bite the loop:

    1. auto-sync crash: the daemon's sync dispatcher pushes to WORKTRACK_API_URL;
       with no auth token it gets HTTP 401, and the sync loop takes the daemon down
       (initialize then EOFs for every client). We hard-disable sync in the global
       config so the daemon stays up. Re-enable with `worktrack-mcp auth` + autoSync.

    2. job-object death: a daemon spawned from an agent tool call is inside that
       call's Windows Job Object and gets killed when the call returns. We spawn via
       WMI Win32_Process.Create, which runs under the WMI service and BREAKS AWAY
       from the caller's job, so the daemon survives the agent turn.

  Actions:
    ensure   (default) start the daemon iff one is not already live (idempotent)
    status   print doctor's daemon-singleton line
    restart  stop any live daemon, then ensure
    stop     stop the live daemon

.EXAMPLE
  pwsh scripts/worktrack-daemon.ps1 ensure
#>
[CmdletBinding()]
param(
  [ValidateSet('ensure', 'status', 'restart', 'stop', 'watch', 'install-watchdog', 'uninstall-watchdog')]
  [string]$Action = 'ensure',

  [string]$WorkTrackDir = "$env:LOCALAPPDATA/WorkTrack",
  [int]$ReadyTimeoutSec = 25,

  # 'watch' foreground loop: poll interval + optional run duration (0 = forever)
  [int]$WatchIntervalSec = 30,
  [int]$WatchDurationSec = 0
)

$ErrorActionPreference = 'Stop'
$exe = Join-Path $WorkTrackDir 'mcp/WorkTrack.Mcp.exe'
# WorkTrack.Mcp.exe now serves only daemon/acp-run/db-doctor/sync-repair/migrate; the
# CLI entry point owns `doctor`, so the liveness probe goes through it.
$cli = Join-Path $WorkTrackDir 'mcp/WorkTrack.Cli.exe'
$db  = Join-Path $WorkTrackDir 'worktrack-mcp.db'
$daemonLog = Join-Path $WorkTrackDir 'daemon-supervised.log'
$cfg = Join-Path $env:USERPROFILE '.config/worktrack/mcp.json'

if (-not (Test-Path $exe)) { throw "WorkTrack.Mcp.exe not found at $exe" }
if (-not (Test-Path $cli)) { throw "WorkTrack.Cli.exe not found at $cli" }

$env:WORKTRACK_DB = $db

function Test-DaemonLive {
  $line = (& $cli doctor 2>&1 | Select-String 'daemon singleton')
  return @{
    Live = ($line -match 'one live daemon')
    Line = ($line | Out-String).Trim()
  }
}

function Assert-SyncDisabled {
  # A running auto-sync against an unauthenticated endpoint crashes the daemon.
  # Guard the loop: refuse to start with sync on unless an auth token is present.
  # `worktrack-mcp auth` stores its tokens in credentials.json beside the config, not as
  # authToken inside it; either one means sync is authenticated.
  if (-not (Test-Path $cfg)) { return }
  if (Test-Path (Join-Path (Split-Path $cfg) 'credentials.json')) { return }
  try { $j = Get-Content $cfg -Raw | ConvertFrom-Json } catch { return }
  if ($j.autoSync -eq $true -and [string]::IsNullOrEmpty($j.authToken)) {
    Write-Warning "config autoSync=true but authToken unset -> daemon will 401-crash. Disabling autoSync in $cfg."
    $j.autoSync = $false
    ($j | ConvertTo-Json -Depth 10) | Set-Content -Path $cfg -Encoding utf8
  }
}

function Stop-Daemon {
  # Match ONLY the daemon (spawned with the `daemon` arg). Never match by bare
  # image name — client shims are also WorkTrack.Mcp.exe, and killing them severs
  # every live MCP session (2026-07 fleet audit: restart severed all shim pipes).
  $procs = Get-CimInstance Win32_Process |
    Where-Object { $_.CommandLine -match 'WorkTrack\.Mcp.*\sdaemon(\s|$)' }
  foreach ($p in $procs) {
    try { Stop-Process -Id $p.ProcessId -Force -ErrorAction Stop; Write-Output "stopped daemon pid $($p.ProcessId)" }
    catch { Write-Output "could not stop pid $($p.ProcessId): $_" }
  }
  if (-not $procs) { Write-Output 'no daemon process to stop' }
}

function Start-DaemonDetached {
  Assert-SyncDisabled
  # Spawn via WMI so the daemon breaks away from this call's job object and survives.
  # WMI-created processes inherit the WMI service environment (NOT this shell), so we
  # inject WORKTRACK_DB via `set` inside the cmd wrapper rather than relying on our env.
  # (The global config dbPath is the primary source; this is belt-and-suspenders.)
  # PATH likewise: the service environment carries the MACHINE path only, and the daemon
  # spawns agents by bare name (`opencode acp`) from user-PATH dirs — without this every
  # acp_agent step fails start_failed ("cannot find the file specified") in ~400ms.
  $path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
  $cmd = 'cmd.exe /c "set "WORKTRACK_DB={0}" && set "PATH={1}" && "{2}" daemon >> "{3}" 2>&1"' -f $db, $path, $exe, $daemonLog
  $res = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $cmd }
  if ($res.ReturnValue -ne 0) { throw "Win32_Process.Create failed (ReturnValue=$($res.ReturnValue))" }
  Write-Output "spawned supervised daemon (launcher pid $($res.ProcessId)); waiting for ready..."
  $deadline = (Get-Date).AddSeconds($ReadyTimeoutSec)
  while ((Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 800
    $s = Test-DaemonLive
    if ($s.Live) { Write-Output "daemon ready: $($s.Line)"; return $true }
  }
  Write-Warning "daemon not ready within ${ReadyTimeoutSec}s; see $daemonLog"
  return $false
}

$TaskName = 'WorkTrackDaemonWatchdog'

function Test-WatchdogProcess {
  Get-CimInstance Win32_Process | Where-Object {
    $_.CommandLine -match 'worktrack-daemon\.ps1.*\bwatch\b'
  }
}

function Start-WatchdogDetached {
  # Non-elevated fallback: spawn the foreground `watch` loop as a WMI-detached process so
  # it survives the agent session and keeps restarting the daemon on crash. Idempotent.
  $existing = Test-WatchdogProcess
  if ($existing) { Write-Output "watchdog already running (pid $($existing.ProcessId | Select-Object -First 1))"; return }
  $pwsh = (Get-Process -Id $PID).Path
  $wlog = Join-Path $WorkTrackDir 'watchdog.log'
  $cmd = 'cmd.exe /c ""{0}" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{1}" watch >> "{2}" 2>&1"' -f $pwsh, $PSCommandPath, $wlog
  $res = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $cmd }
  if ($res.ReturnValue -ne 0) { throw "watchdog spawn failed (ReturnValue=$($res.ReturnValue))" }
  Write-Output "spawned detached watchdog (launcher pid $($res.ProcessId)); log: $wlog"
}

function Install-Watchdog {
  # Preferred: a per-user Scheduled Task (survives reboot). Falls back to a WMI-detached
  # `watch` loop when task registration is denied (non-elevated session). Either way a
  # crashed daemon comes back automatically. The WMI spawn survives one agent turn; the
  # watchdog survives the daemon's own recurring crashes.
  $self = $PSCommandPath
  $pwsh = (Get-Process -Id $PID).Path
  try {
    $action = New-ScheduledTaskAction -Execute $pwsh `
      -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$self`" ensure"
    $trigger = New-ScheduledTaskTrigger -Once -At (Get-Date) `
      -RepetitionInterval (New-TimeSpan -Minutes 1)
    $atLogon = New-ScheduledTaskTrigger -AtLogOn
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
      -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 5)
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger @($trigger, $atLogon) `
      -Settings $settings -Description 'Keeps the WorkTrack MCP daemon alive for the /worktrack loop.' `
      -Force -ErrorAction Stop | Out-Null
    Write-Output "installed watchdog scheduled task '$TaskName' (runs ensure every 1 min + at logon)"
  } catch {
    Write-Warning "scheduled-task registration failed ($($_.Exception.Message.Trim())); falling back to detached watchdog process (no reboot persistence — re-run after reboot, or install the task from an elevated shell)."
    Start-WatchdogDetached
  }
}

function Uninstall-Watchdog {
  $did = $false
  if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    Write-Output "removed watchdog scheduled task '$TaskName'"; $did = $true
  }
  foreach ($p in Test-WatchdogProcess) {
    try { Stop-Process -Id $p.ProcessId -Force -ErrorAction Stop; Write-Output "stopped detached watchdog pid $($p.ProcessId)"; $did = $true } catch {}
  }
  if (-not $did) { Write-Output 'no watchdog installed' }
}

function Watch-Loop {
  # Foreground supervisor loop (fallback when a scheduled task isn't wanted). Keeps the
  # daemon alive; exits after WatchDurationSec (0 = forever / until Ctrl+C).
  $end = if ($WatchDurationSec -gt 0) { (Get-Date).AddSeconds($WatchDurationSec) } else { [datetime]::MaxValue }
  Write-Output "watch loop: interval=${WatchIntervalSec}s duration=$([int]$WatchDurationSec)s"
  while ((Get-Date) -lt $end) {
    $s = Test-DaemonLive
    if (-not $s.Live) { Write-Output "$(Get-Date -Format o): daemon down -> restarting"; Start-DaemonDetached | Out-Null }
    Start-Sleep -Seconds $WatchIntervalSec
  }
}

switch ($Action) {
  'status'  { $s = Test-DaemonLive; Write-Output $s.Line; if (-not $s.Live) { exit 1 } }
  'stop'    { Stop-Daemon }
  'restart' { Stop-Daemon; Start-Sleep -Seconds 1; if (-not (Start-DaemonDetached)) { exit 1 } }
  'ensure'  {
    $s = Test-DaemonLive
    if ($s.Live) { Write-Output "already live: $($s.Line)" }
    elseif (-not (Start-DaemonDetached)) { exit 1 }
  }
  'watch'              { Watch-Loop }
  'install-watchdog'   { Install-Watchdog }
  'uninstall-watchdog' { Uninstall-Watchdog }
}
