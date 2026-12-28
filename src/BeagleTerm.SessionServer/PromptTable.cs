using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Gives the PowerShell terminals this host starts the <c>tbl</c> command (docs/features/tbl.md), after the person's own
/// profile has run and without writing any profile file or execution policy: a plain <c>pwsh</c> or <c>powershell</c> is
/// started with <c>-NoExit -Command</c> and one import. A command line with arguments of the person's own is never changed.
///
/// <para>
/// The module is loaded from a copy under this instance's data directory, never from the install: a shell keeps the file
/// it loaded open, and on Windows that would stop the next version from replacing the install directory while any
/// PowerShell terminal is open (<see cref="ServerImage"/> has the same reason). The copy names the install, where the
/// module finds bctl.
/// </para>
/// </summary>
internal static class PromptTable
{
    public const string ModuleFile = "BeagleTerm.Tbl.dll";
    /// <summary>The file in a copy that says where bctl is.</summary>
    public const string ToolsFile = "tools.path";

    /// <summary>How long after its start the daemon removes the copies of other builds.</summary>
    private static readonly TimeSpan SweepAfter = TimeSpan.FromMinutes(5);

    private static string? s_root;
    private static bool s_offHere;

    /// <summary>Settings > Add-ons switched it off on this host: terminals started from now on lack it.</summary>
    internal static bool OffHere { get => Volatile.Read(ref s_offHere); set => Volatile.Write(ref s_offHere, value); }

    /// <summary>Whether this install has the module and the tool it needs.</summary>
    public static bool Shipped(string tools) =>
        File.Exists(Path.Combine(tools, "tbl", ModuleFile)) && File.Exists(Path.Combine(tools, CliTool.FileName));

    /// <summary>The real daemon's only: a test daemon has no root, so it writes nothing and changes no command line.</summary>
    public static void StartForDaemon()
    {
        Volatile.Write(ref s_root, BeagleTermPaths.PromptTableDirectory);
        _ = Task.Run(async () =>
        {
            if (!Shipped(ServerImage.ToolDirectory) || Prepare(BeagleTermPaths.PromptTableDirectory, ServerImage.ToolDirectory) is not { } copy) return;
            // A shell the daemon before this one started may still be in its profile, and loads its copy after that. Only
            // Windows would refuse to remove a copy in use.
            await Task.Delay(SweepAfter).ConfigureAwait(false);
            ServerImage.Sweep(BeagleTermPaths.PromptTableDirectory, Path.GetFileName(copy), m => ServerLog.Log("tbl: " + m));
        });
    }

    /// <summary>The argv to start. Never throws: without the module a terminal is the plain one.</summary>
    public static string[] Apply(string executable, string[]? args)
    {
        var given = args ?? [];
        if (Volatile.Read(ref s_root) is not { } root || OffHere || !IsPlainShell(executable, given)) return given;
        var tools = ServerImage.ToolDirectory;
        if (!Shipped(tools) || Prepare(root, tools) is not { } copy) return given;
        return [.. given, "-NoExit", "-Command", Script(copy, root, OperatingSystem.IsWindows())];
    }

    /// <summary>PowerShell with nothing asked of it beyond, at most, no banner.</summary>
    internal static bool IsPlainShell(string executable, string[] args) =>
        MinimalShells.ShellName(executable) is "pwsh" or "powershell"
        && args.All(a => a.Equals("-NoLogo", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What the shell runs before its first prompt. One pair of braces, so no variable is left behind, and a failure of any
    /// kind ends in the prompt. The person's own <c>tbl</c> keeps its name; both notices are given once, not at every start.
    /// </summary>
    internal static string Script(string copy, string root, bool windows)
    {
        var module = Quote(Path.Combine(copy, ModuleFile));
        // On Linux and macOS tbl is also a page formatter of the system's (groff), which nobody types at this prompt.
        var programs = windows ? "Application,ExternalScript" : "ExternalScript";
        return "& { try { "
            + "$own = (Test-Path Alias:tbl) -or (Test-Path Function:tbl) -or [bool](Get-Command tbl -CommandType " + programs + " -ErrorAction Ignore); "
            + "if ($own) { Import-Module " + module + " -Global -Cmdlet Show-BeagleTable -ErrorAction Stop; "
            + Once(Path.Combine(root, "own-tbl.said"), "'You already have a command named tbl, so BeagleTerm left it alone. BeagleTerm''s command is Show-BeagleTable.'")
            // The alias a module exports lands in the scope that imports it, this block's, whatever -Global says.
            + " } else { Import-Module " + module + " -Global -ErrorAction Stop; Set-Alias tbl Show-BeagleTable -Scope Global } "
            + "} catch { "
            + Once(copy + ".failed", "('BeagleTerm could not load its tbl command: ' + $_.Exception.Message)")
            + " } }";
    }

    private static string Once(string marker, string message)
    {
        var file = Quote(marker);
        return "if (-not (Test-Path -LiteralPath " + file + ")) { Write-Host " + message
            + "; $null = New-Item -ItemType File -Path " + file + " -ErrorAction Ignore }";
    }

    /// <summary>A literal string. PowerShell ends one at a typographic quote as well, and takes a doubled one as itself.</summary>
    internal static string Quote(string s)
    {
        var b = new StringBuilder("'");
        foreach (var c in s)
        {
            if (c is '\'' or '\u2018' or '\u2019' or '\u201a' or '\u201b') b.Append(c);
            b.Append(c);
        }
        return b.Append('\'').ToString();
    }

    /// <summary>
    /// The copy of the module for this build under <paramref name="root"/>, made when it is missing: staged and renamed into
    /// place, so it is whole or not there. Null, and logged, when it cannot be made.
    /// </summary>
    internal static string? Prepare(string root, string tools)
    {
        string? staging = null;
        try
        {
            var module = File.ReadAllBytes(Path.Combine(tools, "tbl", ModuleFile));
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            sha.AppendData(module);
            sha.AppendData(Encoding.UTF8.GetBytes(tools));
            var copy = Path.Combine(root, Convert.ToHexString(sha.GetHashAndReset())[..16].ToLowerInvariant());
            if (File.Exists(Path.Combine(copy, ModuleFile))) return copy;

            staging = Path.Combine(root, $".staging-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}");
            Directory.CreateDirectory(staging);
            File.WriteAllBytes(Path.Combine(staging, ModuleFile), module);
            File.WriteAllText(Path.Combine(staging, ToolsFile), tools);
            // A virus scanner may still be reading the new file, which refuses the rename for a moment.
            for (var tries = 0; ; tries++)
            {
                try { Directory.Move(staging, copy); return copy; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (File.Exists(Path.Combine(copy, ModuleFile))) return copy;
                    if (tries == 10) throw;
                    Thread.Sleep(100);
                }
            }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"tbl: could not prepare the module under {root} ({ex.GetType().Name}: {ex.Message}); PowerShell terminals start without it");
            return null;
        }
        finally
        {
            try { if (staging is not null && Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (Exception ex) { ServerLog.Log($"tbl: could not remove {staging}: {ex.Message}"); }
        }
    }

    /// <summary>For tests that start a shell the way the daemon does.</summary>
    internal static void SetRootForTests(string? root) => Volatile.Write(ref s_root, root);
}
