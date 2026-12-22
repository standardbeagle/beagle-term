using System.Text;

namespace BeagleTerm.Utilities;

/// <summary>
/// The private directory where the .NET runtime puts the per-process endpoints of this app's own processes on Unix:
/// the diagnostics socket <c>dotnet-diagnostic-*</c> and the debugger FIFOs <c>clr-debug-pipe-*</c>.
///
/// <para>The runtime puts them in <c>$TMPDIR</c>, a directory every user shares. A kill leaves them behind, and
/// daemons here are killed routinely. The daemon used to find and delete the leftovers by listing the shared temp
/// directory and matching names. That made an internal process depend on outside state, and a name match in a
/// shared directory can remove another instance's or another user's live endpoint. Now this app's own processes
/// are launched with <c>TMPDIR</c> pointing at <c>&lt;socket directory&gt;/rt</c>. That directory is 0700 and this
/// user's own, nothing else writes there, and it is the only directory swept. PowerShell's
/// <c>CoreFxPipe_PSHost.*</c> pipe is not created at all (<c>RuntimeTempAdoption</c> in the daemon): its name is
/// too long for a socket path in any private directory.</para>
///
/// <para><b>Only this app's processes see the private <c>TMPDIR</c>.</b> A launch sets <c>TMPDIR</c> to the
/// directory and records the user's own value in <see cref="UserTempVariable"/>. The process puts the user's value
/// back at startup (<see cref="TakeUserTempBack"/>), so its shells and their programs see the user's
/// <c>TMPDIR</c>. The runtime has already created its endpoints by then.</para>
///
/// <para><b>Every endpoint must fit a socket path.</b> An endpoint name is at most
/// <see cref="MaxEndpointNameBytes"/> bytes, and <c>sun_path</c> holds 107. A socket directory too deep for that is
/// not used. The endpoints then stay in <c>$TMPDIR</c>, and the daemon logs that it sweeps nothing. It never
/// binds a path that is too long.</para>
/// </summary>
public static class RuntimeTempDirectory
{
    /// <summary>The directory's name inside a socket directory.</summary>
    public const string DirName = "rt";

    /// <summary>
    /// The longest endpoint name the runtime makes here:
    /// <c>dotnet-diagnostic-&lt;pid&gt;-&lt;start ticks&gt;-socket</c>, with a 7-digit pid and a 20-digit key.
    /// </summary>
    public const int MaxEndpointNameBytes = 54;

    /// <summary>The longest socket path a <c>bind()</c> takes: <c>sun_path</c> is 108 bytes, NUL included.</summary>
    public const int MaxSunPathBytes = 107;

    /// <summary>
    /// The user's own <c>TMPDIR</c>, carried by a launch that points <c>TMPDIR</c> at the private directory.
    /// <c>+&lt;value&gt;</c> when it was set, <see cref="UnsetMarker"/> when it was not.
    /// </summary>
    public const string UserTempVariable = "BEAGLE_USER_TMPDIR";

    /// <summary><see cref="UserTempVariable"/>'s value for a user with no <c>TMPDIR</c>.</summary>
    public const string UnsetMarker = "-";

    public const string TempVariable = "TMPDIR";

    /// <summary>Whether <paramref name="directory"/> can hold every endpoint name as a bindable socket path.</summary>
    public static bool Fits(string directory) =>
        Encoding.UTF8.GetByteCount(directory) + 1 + MaxEndpointNameBytes <= MaxSunPathBytes;

    /// <summary>
    /// The private runtime temp directory for this user and instance, or null when there is no such directory on
    /// this platform or no socket directory is short enough. Pure: it creates nothing (see <see cref="Ensure"/>).
    /// The directory is the first socket directory, in <see cref="SocketPathBuilder"/>'s order, where it fits.
    /// That is <c>$_BD/rt</c> on a remote host whenever <c>$_BD/rt</c> fits.
    /// </summary>
    public static string? For(PathSettings settings)
    {
        if (OperatingSystem.IsWindows()) return null;
        foreach (var dir in SocketPathBuilder.CandidateDirectories(settings))
        {
            var candidate = Path.Combine(dir, DirName);
            if (Fits(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Makes <paramref name="directory"/> and its socket directory, 0700 and this user's own. Returns false, having
    /// changed nothing it does not own, when either is a link or another user's.
    /// </summary>
    public static bool Ensure(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        if (parent is null) return false;
        try { PrivateDirectory.EnsureSocketDirectory(parent); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        return PrivateDirectory.TryEnsure(directory);
    }

    /// <summary>
    /// The variables that launch one of this app's processes with its runtime endpoints in
    /// <paramref name="directory"/>. <paramref name="userTemp"/> is the user's <c>TMPDIR</c> (null when unset),
    /// which the process takes back at startup.
    /// </summary>
    public static IReadOnlyDictionary<string, string> LaunchVariables(string directory, string? userTemp) => new Dictionary<string, string>
    {
        [TempVariable] = directory,
        [UserTempVariable] = userTemp is null ? UnsetMarker : "+" + userTemp,
    };

    /// <summary>
    /// Points <paramref name="environment"/> (a child's start info) at the private directory, when there is one and
    /// it can be made private. The user's <c>TMPDIR</c> is taken from <paramref name="environment"/> itself. A
    /// launch that inherited a redirect (it already carries <see cref="UserTempVariable"/>) is left as it is.
    /// </summary>
    /// <returns>The directory the child was pointed at, or null.</returns>
    public static string? ApplyTo(IDictionary<string, string?> environment, PathSettings settings)
    {
        if (environment.TryGetValue(UserTempVariable, out var already) && already is not null) return null;
        if (For(settings) is not { } dir || !Ensure(dir)) return null;
        environment.TryGetValue(TempVariable, out var userTemp);
        foreach (var (k, v) in LaunchVariables(dir, userTemp)) environment[k] = v;
        return dir;
    }

    /// <summary>
    /// Whether the build <paramref name="command"/> starts gives the user's <c>TMPDIR</c> back: its core library names
    /// <see cref="UserTempVariable"/>. Asked of the files because the caller is another build, and nothing the successor
    /// could say would come before the runtime has made its endpoints. Any doubt is a no.
    /// </summary>
    public static bool IsKnownTo(IReadOnlyList<string> command)
    {
        foreach (var word in command.Take(2)) // the server itself, or dotnet and the server's dll
        {
            if (!Path.IsPathRooted(word)) continue;
            var core = Path.Combine(Path.GetDirectoryName(word)!, "BeagleTerm.Core.dll");
            try
            {
                if (File.Exists(core) && File.ReadAllBytes(core).AsSpan().IndexOf(Encoding.Unicode.GetBytes(UserTempVariable)) >= 0) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a no */ }
        }
        return false;
    }

    /// <summary>
    /// Reads <see cref="UserTempVariable"/>. <paramref name="carried"/> is false when the launch carried none.
    /// <paramref name="userTemp"/> is the user's <c>TMPDIR</c>: null when it was unset, or when the value is not
    /// one this app writes.
    /// </summary>
    public static bool ParseUserTemp(string? marker, out string? userTemp)
    {
        userTemp = null;
        if (marker is null) return false;
        if (marker == UnsetMarker) return true;
        if (marker.Length > 0 && marker[0] == '+') { userTemp = marker[1..]; return true; }
        return false;
    }

    /// <summary>
    /// At startup: puts the user's <c>TMPDIR</c> back in this process's environment and removes the marker, so
    /// the process's children inherit what the user has. Returns the private directory the launch pointed
    /// <c>TMPDIR</c> at, or null for a launch that did not.
    /// </summary>
    public static string? TakeUserTempBack()
    {
        if (!ParseUserTemp(Environment.GetEnvironmentVariable(UserTempVariable), out var userTemp)) return null;
        var redirected = Environment.GetEnvironmentVariable(TempVariable);
        Environment.SetEnvironmentVariable(TempVariable, userTemp);
        Environment.SetEnvironmentVariable(UserTempVariable, null);
        return redirected;
    }
}
