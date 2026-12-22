namespace BeagleTerm.Utilities;

/// <summary>
/// Where a daemon's helper link (a runspace host, the PTY host, a live upgrade's handover) listens.
///
/// <para>On Windows a pipe name is a name: the pipe namespace is the kernel's, and the pipe is created current-user-only.
/// On Unix .NET makes a named pipe a Unix socket at <c>$TMPDIR/CoreFxPipe_&lt;name&gt;</c>: a predictable name in a
/// directory every user can write, which another user could take first (the link then fails to come up) and which tied
/// these links to the temp directory's state. A ROOTED name is used as the socket path as it stands, so on Unix the
/// name becomes a socket in this user's private runtime directory (<see cref="SocketPathBuilder"/>, made 0700 here),
/// under the same 100-byte rule as every other socket.</para>
///
/// <para>The endpoint string is what is passed around (a host's <c>--pipe</c>, a handover's name): a host from a build
/// before this keeps the plain name it was given, which still resolves where it always did.</para>
/// </summary>
public static class HostPipeEndpoint
{
    /// <summary>The endpoint for <paramref name="pipeName"/>: the name itself on Windows, a private socket path on Unix.</summary>
    public static string For(string pipeName) => For(pipeName, PathSettings.Current);

    public static string For(string pipeName, PathSettings settings)
    {
        if (OperatingSystem.IsWindows() || Path.IsPathRooted(pipeName)) return pipeName;
        var path = SocketPathBuilder.Build(pipeName, settings);
        PrivateDirectory.EnsureSocketDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    /// <summary>
    /// Removes the socket a host that was killed left at <paramref name="endpoint"/> (one that exits by itself removes its
    /// own). Only for whoever ended the host. A plain name is no path and is left alone.
    /// </summary>
    public static void Remove(string endpoint)
    {
        if (OperatingSystem.IsWindows() || !Path.IsPathRooted(endpoint)) return;
        try { File.Delete(endpoint); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a leftover in our own directory */ }
    }

    /// <summary>A short label for logs and lock files: the endpoint's file name without its extension.</summary>
    public static string Label(string endpoint) =>
        Path.IsPathRooted(endpoint) ? Path.GetFileNameWithoutExtension(endpoint) : endpoint;
}
