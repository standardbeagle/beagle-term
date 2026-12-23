using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.PowerShell.Remoting;

/// <summary>
/// Why PowerShell remoting over SSH does not open on a host that accepts an ordinary SSH login. sshd says the
/// same thing ("subsystem request failed") whether PowerShell is not installed, is installed without the
/// <c>powershell</c> subsystem, or cannot start, so the host is asked over an SSH exec: what PowerShell it has,
/// whether that runs, and what its sshd_config names. The probe reads; it changes nothing.
/// </summary>
internal static partial class PsRemoteSshProbe
{
    internal const string Prefix = "BEAGLE_PSR_";
    internal const string DoneLine = Prefix + "DONE=1";

    /// <summary>The PowerShell release the install commands fetch; its .deb and .rpm bring their own ICU dependency.</summary>
    internal const string PowerShellVersion = "7.7.1";

    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private const int MaxOutput = 256 * 1024;

    /// <summary>The questions for a Unix host, in POSIX shell.</summary>
    internal const string UnixScript =
        "echo \"" + Prefix + "OS=$(uname -s)\"; echo \"" + Prefix + "ARCH=$(uname -m)\"; " +
        "sed -n -e 's/^ID=/" + Prefix + "REL=&/p' -e 's/^ID_LIKE=/" + Prefix + "REL=&/p' -e 's/^VERSION_ID=/" + Prefix + "REL=&/p' /etc/os-release 2>/dev/null; " +
        "p=$(command -v pwsh 2>/dev/null); " +
        "[ -n \"$p\" ] || for c in /usr/bin/pwsh /usr/local/bin/pwsh /opt/microsoft/powershell/7/pwsh /snap/bin/pwsh /opt/homebrew/bin/pwsh; do [ -x \"$c\" ] && { p=$c; break; }; done; " +
        "echo \"" + Prefix + "PWSH=$p\"; " +
        "if [ -r /etc/ssh/sshd_config ]; then echo " + Prefix + "CONFIG=read; fi; " +
        "s=$(cat /etc/ssh/sshd_config.d/*.conf /etc/ssh/sshd_config 2>/dev/null | grep -iE '^[[:space:]]*subsystem[[:space:]]+powershell[[:space:]]' | head -n 1); " +
        "echo \"" + Prefix + "SUBSYSTEM=$s\"; " +
        // The program the subsystem line names: the first absolute path that is pwsh itself.
        "q=$(printf '%s' \"$s\" | tr ' \\t' '\\n\\n' | grep -E '^/.*pwsh$' | head -n 1); " +
        "if [ -n \"$q\" ] && [ ! -x \"$q\" ]; then echo " + Prefix + "SUBSYSTEM_PROGRAM=missing; fi; " +
        "r=${q:-$p}; [ -x \"$r\" ] || r=$p; " +
        "if [ -n \"$r\" ]; then o=$(\"$r\" -NoLogo -NoProfile -NonInteractive -Command 'exit 0' </dev/null 2>&1); e=$?; " +
        "echo \"" + Prefix + "RUN=$e\"; [ $e -eq 0 ] || printf '%s\\n' \"$o\" | head -c 65536 | sed 's/^/" + Prefix + "OUT=/'; fi; " +
        // systemctl can be installed where systemd does not run (a container): only a running one restarts anything.
        "if [ -d /run/systemd/system ] && command -v systemctl >/dev/null 2>&1; then for u in ssh sshd; do systemctl cat $u.service >/dev/null 2>&1 && { echo \"" + Prefix + "UNIT=$u\"; break; }; done; fi; " +
        "echo " + DoneLine;

    /// <summary>The same questions for Windows, for <c>powershell -EncodedCommand</c>.</summary>
    internal const string WindowsScript =
        "$p = (Get-Command pwsh -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source; " +
        "if (-not $p) { $c = Join-Path $env:ProgramFiles 'PowerShell\\7\\pwsh.exe'; if (Test-Path $c) { $p = $c } }; " +
        // sshd splits the subsystem line at spaces, so a path under Program Files needs its short form.
        "if ($p -and $p.Contains(' ')) { $p = (New-Object -ComObject Scripting.FileSystemObject).GetFile($p).ShortPath }; " +
        "'" + Prefix + "OS=Windows'; \"" + Prefix + "PWSH=$($p -replace '\\\\','/')\"; " +
        "$f = Join-Path $env:ProgramData 'ssh\\sshd_config'; " +
        "try { $t = Get-Content $f -ErrorAction Stop; '" + Prefix + "CONFIG=read'; " +
        "\"" + Prefix + "SUBSYSTEM=$($t | Where-Object { $_ -match '^\\s*subsystem\\s+powershell\\s' } | Select-Object -First 1)\" } catch {}; " +
        "if ($p) { & $p -NoLogo -NoProfile -NonInteractive -Command 'exit 0' 2>&1 | Out-Null; \"" + Prefix + "RUN=$LASTEXITCODE\" }; " +
        "'" + DoneLine + "'";

    /// <summary>Asks the host; null when it could not be asked (no exec, no answer in time).</summary>
    internal static async Task<string?> AskAsync(PsRemoteTransportConfig config, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Budget);
        try
        {
            var answer = await ExecAsync(config, "sh -c " + SingleQuote(UnixScript), budget.Token).ConfigureAwait(false);
            if (answer.Contains(DoneLine, StringComparison.Ordinal)) return answer;
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsScript));
            answer = await ExecAsync(config, $"powershell -NoLogo -NoProfile -NonInteractive -EncodedCommand {encoded}", budget.Token).ConfigureAwait(false);
            return answer.Contains(DoneLine, StringComparison.Ordinal) ? answer : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return null; }
    }

    /// <summary>
    /// Whether sshd refuses the <c>powershell</c> subsystem. The SDK reports only that its ssh process ended,
    /// and sshd_config may be root's alone to read (Fedora), so sshd itself is asked.
    /// </summary>
    internal static async Task<bool> SubsystemRefusedAsync(PsRemoteTransportConfig config, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Budget);
        try
        {
            // "-s" makes the last argument a subsystem name. Its input is closed at once, so one that exists ends by itself.
            var (_, error) = await RunAsync(["-s", .. SshArguments(config, PsRemoteConnector.SshSubsystem)], budget.Token).ConfigureAwait(false);
            return error.Contains("subsystem request failed", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return false; }
    }

    /// <summary>The ssh command line of a probe: the options the SDK's own connection uses.</summary>
    internal static IReadOnlyList<string> SshArguments(PsRemoteTransportConfig config, string command)
    {
        var args = new List<string> { "-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10" };
        if (Environment.GetEnvironmentVariable(PsRemoteConnector.KnownHostsEnvironmentVariable) is { Length: > 0 } knownHosts)
            args.AddRange(["-o", "UserKnownHostsFile=" + Path.GetFullPath(knownHosts), "-o", "StrictHostKeyChecking=accept-new"]);
        args.AddRange(["-p", config.EffectivePort.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        if (config.KeyFile is { Length: > 0 } key) args.AddRange(["-i", key]);
        args.AddRange(["-l", config.Username ?? Environment.UserName, "--", config.Hostname, command]);
        return args;
    }

    private static async Task<string> ExecAsync(PsRemoteTransportConfig config, string command, CancellationToken ct) =>
        (await RunAsync(SshArguments(config, command), ct).ConfigureAwait(false)).Output;

    private static async Task<(string Output, string Error)> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("ssh"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren(),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("ssh did not start");
        try
        {
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEndAsync(ct);
            var text = new StringBuilder();
            var buffer = new char[4096];
            int n;
            while ((n = await process.StandardOutput.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                if (text.Length < MaxOutput) text.Append(buffer, 0, n);
            var said = await error.ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return (text.ToString(), said);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
    }

    private static string SingleQuote(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    // ---- what the answers mean ---------------------------------------------------------------------

    [GeneratedRegex(@"^(/|[A-Za-z]:/)[A-Za-z0-9._~/+-]{1,200}$")] private static partial Regex SafePath();

    /// <summary>
    /// What the host needs before remoting over SSH works, or null when the answers show nothing wrong.
    /// </summary>
    /// <param name="subsystemRefused">sshd refused the subsystem: proof it has none, where its config could not be read.</param>
    internal static HostSetupProblem? Judge(string? answer, bool subsystemRefused)
    {
        var lines = (answer ?? "").Split('\n').Select(l => l.Trim()).ToList();
        if (!lines.Contains(DoneLine)) return null;
        string Fact(string name) =>
            lines.FirstOrDefault(l => l.StartsWith($"{Prefix}{name}=", StringComparison.Ordinal))?[(Prefix.Length + name.Length + 1)..] ?? "";
        IEnumerable<string> All(string name) =>
            lines.Where(l => l.StartsWith($"{Prefix}{name}=", StringComparison.Ordinal)).Select(l => l[(Prefix.Length + name.Length + 1)..]);

        var system = Fact("OS");
        var os = HostOs.Parse(All("REL"));
        var pwsh = Fact("PWSH");
        if (pwsh.Length == 0) return InstallPowerShell(system, os, Fact("ARCH"));
        // A path this would have to quote is not put in a command that edits sshd_config.
        var path = SafePath().IsMatch(pwsh) ? pwsh : null;

        if (Fact("RUN") is { Length: > 0 } exit && exit != "0")
        {
            var why = HostSetup.Diagnose(string.Join('\n', All("OUT")), os);
            return why is null
                ? new HostSetupProblem(HostSetupKind.SshSubsystem, "PowerShell is installed there but does not start", null,
                    "Run pwsh on that host to see why.")
                : why with { Reason = $"PowerShell there cannot start: {why.Reason}" };
        }

        var subsystem = Fact("SUBSYSTEM");
        var fix = AddSubsystem(system, path, Fact("UNIT"));
        if (subsystem.Length > 0 && Fact("SUBSYSTEM_PROGRAM") == "missing")
            return fix with { Reason = "sshd's powershell subsystem names a program that is not there" };
        if (subsystem.Length == 0 && (Fact("CONFIG") == "read" || subsystemRefused)) return fix;
        if (subsystem.Length > 0 && subsystemRefused)
            return new HostSetupProblem(HostSetupKind.SshSubsystem,
                "sshd has the powershell subsystem in its configuration but has not been restarted since", Restart(system, Fact("UNIT")),
                "Restart sshd on that host.") { RunOn = system == "Windows" ? "that host, in PowerShell as administrator" : null };
        return null;
    }

    internal static HostSetupProblem InstallPowerShell(string system, HostOs os, string arch)
    {
        const string release = "https://github.com/PowerShell/PowerShell/releases/download/v" + PowerShellVersion + "/powershell";
        var x64 = arch is "x86_64" or "";
        var command = (system, os.Packages) switch
        {
            ("Windows", _) => "winget install --id Microsoft.PowerShell --source winget",
            ("Darwin", _) => "brew install powershell",
            (_, PackageManager.Apt) when x64 =>
                // Any failed download is tried again, one that breaks off partway too: curl's own option for that is newer than
                // the curl of Ubuntu 20.04 and Debian 10. The loop ends as its last curl did, so nothing is installed if all fail.
                "sudo apt-get update && sudo apt-get install -y curl ca-certificates && " +
                $"for wait in 0 2 5; do sleep $wait; curl -fsSL -o /tmp/powershell.deb {release}_{PowerShellVersion}-1.deb_amd64.deb && break; done && sudo apt-get install -y /tmp/powershell.deb",
            (_, PackageManager.Dnf) when x64 => $"sudo dnf install -y {release}-{PowerShellVersion}-1.rh.x86_64.rpm",
            (_, PackageManager.Yum) when x64 => $"sudo yum install -y {release}-{PowerShellVersion}-1.rh.x86_64.rpm",
            _ => null,
        };
        return new HostSetupProblem(HostSetupKind.PowerShellMissing, "PowerShell is not installed", command,
            "Install PowerShell 7 on that host: https://aka.ms/powershell")
        { RunOn = system == "Windows" ? "that host, in PowerShell" : null };
    }

    /// <summary>
    /// Adds (or replaces) the subsystem line with the host's own PowerShell. sshd's config is copied first and
    /// checked with <c>sshd -t</c> before the restart; if either fails the copy goes back, so sshd is never left
    /// with a config it will not start from. The line goes first: one at the end could fall inside a Match block.
    /// </summary>
    private static HostSetupProblem AddSubsystem(string system, string? pwsh, string unit)
    {
        const string reason = "PowerShell is installed there, but sshd has no powershell subsystem";
        const string opens = "lets anyone who can log in over SSH open a PowerShell session as themselves";
        if (pwsh is null)
            return new HostSetupProblem(HostSetupKind.SshSubsystem, reason, null,
                "Add a line 'Subsystem powershell <path to pwsh> -sshs -nologo' to sshd_config on that host, check it with 'sshd -t', and restart sshd.");
        var line = $"Subsystem powershell {pwsh} -sshs -nologo";
        var command = system == "Windows"
            ? "$f = \"$env:ProgramData\\ssh\\sshd_config\"; Copy-Item $f \"$f.beagleterm-backup\" -Force; " +
              $"Set-Content $f (@('{line}') + (Get-Content \"$f.beagleterm-backup\" | Where-Object {{ $_ -notmatch '^\\s*subsystem\\s+powershell\\s' }})); " +
              "& \"$env:WINDIR\\System32\\OpenSSH\\sshd.exe\" -t; if ($LASTEXITCODE -eq 0) { Restart-Service sshd } " +
              "else { Copy-Item \"$f.beagleterm-backup\" $f -Force; Write-Error 'sshd refused the change; its configuration was put back' }"
            : "sudo sh -c 'f=/etc/ssh/sshd_config; b=$f.beagleterm-backup; cp -p $f $b || exit 1; mkdir -p /run/sshd 2>/dev/null; " +
              $"{{ echo \"{line}\"; grep -viE \"^[[:space:]]*subsystem[[:space:]]+powershell[[:space:]]\" $b; }} > $f; " +
              $"if $(command -v sshd || echo /usr/sbin/sshd) -t && {RestartStep(system, unit)}; then echo \"sshd now serves PowerShell\"; " +
              "else cp -p $b $f; echo \"sshd refused the change; its configuration was put back\"; exit 1; fi'";
        return new HostSetupProblem(HostSetupKind.SshSubsystem, reason, command, null)
        {
            Opens = opens,
            RunOn = system == "Windows" ? "that host, in PowerShell as administrator" : null,
        };
    }

    private static string RestartStep(string system, string unit) => system == "Darwin"
        ? "launchctl kickstart -k system/com.openssh.sshd"
        : unit is "ssh" or "sshd" ? $"systemctl restart {unit}" : "{ service ssh restart || service sshd restart; }";

    private static string Restart(string system, string unit) => system == "Windows"
        ? "Restart-Service sshd"
        : $"sudo sh -c '{RestartStep(system, unit)}'";
}
