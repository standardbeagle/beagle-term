namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// A live upgrade's successor inherits the donor's standard output and error. A donor started by a build that kept its
/// startup log at <c>/tmp/beagle-term-daemon-&lt;uid&gt;-&lt;instance&gt;.log</c> hands on a file every local user can read, and
/// upgrades hand it on again. The successor makes that file its owner's alone, through the descriptor itself; the
/// next cold start removes it (<c>RemoteConnectionBase.DaemonStartScript</c>).
/// </summary>
internal static class InheritedStartupLog
{
    private const string LegacyPrefix = "beagle-term-daemon-";

    /// <summary>Standard output and error of this process. Linux only: nothing else had a log there and a live upgrade.</summary>
    internal static void NarrowStandardStreams()
    {
        if (!OperatingSystem.IsLinux()) return;
        Narrow(1);
        Narrow(2);
    }

    /// <summary>Makes the file behind <paramref name="descriptor"/> 0600 when it is one of ours by name; anything else is left alone.</summary>
    internal static void Narrow(int descriptor)
    {
        var link = $"/proc/self/fd/{descriptor}";
        try
        {
            if (new FileInfo(link).LinkTarget is not { } target
                || !Path.GetFileName(target).StartsWith(LegacyPrefix, StringComparison.Ordinal)) return;
            // By the /proc link, so it is the open file that changes, not whatever has that name now.
            File.SetUnixFileMode(link, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"live-upgrade: the inherited startup log stays as it is: {ex.GetType().Name}");
        }
    }
}
