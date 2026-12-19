using System.Management.Automation;
using System.Management.Automation.Runspaces;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Lets a Windows script's <c>curl.exe</c> run on Linux and macOS.
///
/// <para>
/// Windows PowerShell scripts name <c>curl.exe</c>, <c>ssh.exe</c>, <c>git.exe</c> on purpose: in Windows PowerShell
/// <c>curl</c> is an alias of <c>Invoke-WebRequest</c>, and the <c>.exe</c> is how a script reaches the real program.
/// On a Linux or macOS host (a WSL or SSH session) no file has that name, so the line failed with "The term
/// 'curl.exe' is not recognized". When a name ends in <c>.exe</c>, nothing by that name exists, and the bare name is
/// one of <see cref="Names"/> and resolves to a native program, the command runs that program instead.
/// </para>
/// <para>
/// <b>Why an allowlist, not every native name.</b> These are programs that are the same tool, with the same flags, on
/// both systems. Many Windows <c>.exe</c> names collide with a different Unix program of the same bare name —
/// <c>find.exe</c> (a text search, not a file walker), <c>sort.exe</c>, <c>timeout.exe</c>, <c>ping.exe</c>,
/// <c>more.exe</c>, <c>expand.exe</c> — and running those would do something the script never meant, with whatever
/// arguments it passed. Failing to find them, as before, is the safe answer.
/// </para>
/// <para>
/// <b><c>NUL</c>.</b> <c>curl.exe -o NUL</c> is how a Windows script discards a body; on Linux it writes a file named
/// <c>NUL</c> into the current directory. For a command found this way the exact argument <c>NUL</c> (any case) that
/// follows <c>-o</c> or <c>--output</c> of <c>curl</c> becomes <c>/dev/null</c>. Nothing else is rewritten: <c>-o</c>
/// means "output file" only to curl, and <c>&gt; NUL</c> redirection is PowerShell's own, so it is left alone
/// (on a Unix host use <c>&gt; $null</c>, which works on both).
/// </para>
/// <para>
/// The command runs through a small script block that calls the program by its full path: PowerShell still binds
/// its arguments, sets <c>$LASTEXITCODE</c>, pipes input to it and gives it a terminal exactly as it would for the
/// bare name, and the session's environment binder still sees the program (the lookup of a full path raises the same
/// events). A literal <c>--%</c> (stop-parsing) argument cannot cross a script block and is not supported here.
/// </para>
/// </summary>
public static class NativeExeAliases
{
    /// <summary>The programs a <c>&lt;name&gt;.exe</c> may stand for on a non-Windows host. Lowercase.</summary>
    public static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.Ordinal)
    {
        "curl", "wget", "ssh", "scp", "sftp", "ssh-keygen", "ssh-add", "ssh-agent", "ssh-keyscan",
        "git", "gh", "tar", "gzip", "zip", "unzip", "7z", "rsync", "openssl", "gpg",
        "node", "deno", "bun", "python", "python3", "pip", "pip3", "uv", "dotnet", "pwsh", "go", "cargo", "rustc",
        "java", "javac", "docker", "kubectl", "helm", "terraform", "az", "aws", "jq", "rg", "code",
    };

    /// <summary>
    /// The program <paramref name="commandName"/> stands for: its bare name, when it is <c>&lt;name&gt;.exe</c> with no
    /// directory part, the host is not Windows, and the bare name is allowlisted. Null otherwise.
    /// </summary>
    public static string? BareNameFor(string? commandName, bool isWindows)
    {
        if (isWindows || string.IsNullOrEmpty(commandName)) return null;
        if (!commandName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        if (commandName.IndexOfAny(['/', '\\']) >= 0) return null;
        var bare = commandName[..^4].ToLowerInvariant();
        return bare.Length > 0 && Names.Contains(bare) ? bare : null;
    }

    /// <summary>
    /// The arguments as the program should see them: for <c>curl</c>, an exact <c>NUL</c> after <c>-o</c> /
    /// <c>--output</c> is <c>/dev/null</c>. Every other argument, and every argument of any other program, is unchanged.
    /// </summary>
    public static object?[] MapArguments(string bareName, IReadOnlyList<object?> args)
    {
        var mapped = new object?[args.Count];
        for (var i = 0; i < args.Count; i++)
        {
            var value = args[i];
            if (bareName == "curl" && i > 0
                && Unwrap(args[i - 1]) is "-o" or "--output"
                && Unwrap(value) is string s && string.Equals(s, "NUL", StringComparison.OrdinalIgnoreCase))
                value = "/dev/null";
            mapped[i] = value;
        }
        return mapped;
    }

    private static object? Unwrap(object? o) => o is PSObject pso ? pso.BaseObject : o;

    /// <summary>
    /// The script block a <c>&lt;name&gt;.exe</c> lookup is answered with: calls <paramref name="path"/> with the mapped
    /// arguments, passing pipeline input only when there is some (so an interactive program keeps its terminal).
    /// </summary>
    internal static ScriptBlock WrapperFor(string bareName, string path)
    {
        var quotedPath = "'" + path.Replace("'", "''") + "'";
        return ScriptBlock.Create(
            "$__btArgs = [BeagleTerm.PowerShell.NativeExeAliases]::MapArguments('" + bareName + "', $args)\n" +
            "if ($MyInvocation.ExpectingInput) { $input | & " + quotedPath + " @__btArgs } " +
            "else { & " + quotedPath + " @__btArgs }");
    }

    /// <summary>
    /// Installs the lookup on <paramref name="runspace"/> (non-Windows only), behind any not-found action it already
    /// has: that one answers first, and this only answers a name it left unresolved.
    /// <paramref name="resolveExecutable"/> finds a bare name on the session's search path.
    /// </summary>
    internal static void Install(Runspace runspace, Func<string, string?> resolveExecutable)
    {
        if (OperatingSystem.IsWindows()) return;
        var invoke = runspace.SessionStateProxy.InvokeCommand;
        var previous = invoke.CommandNotFoundAction;
        invoke.CommandNotFoundAction = (sender, e) =>
        {
            previous?.Invoke(sender, e);
            if (e.Command is not null || e.CommandScriptBlock is not null) return;
            if (BareNameFor(e.CommandName, isWindows: false) is not { } bare) return;
            if (resolveExecutable(bare) is not { } path) return;
            e.CommandScriptBlock = WrapperFor(bare, path);
            e.StopSearch = true;
        };
    }

    /// <summary>A bare name on the process's own <c>PATH</c>: the resolver for a host without a session environment.</summary>
    internal static string? FindOnProcessPath(string name)
    {
        var searchPath = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(searchPath)) return null;
        foreach (var dir in searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }
}
