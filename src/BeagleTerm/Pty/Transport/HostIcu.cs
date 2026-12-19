using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Whether the host has an ICU that .NET can load, asked in <c>sh</c> at every daemon start and at
/// the staged server's check, so a host that gains one gets full language support at its next start
/// and one that has none still gets a server (<see cref="GlobalizationFallback"/>).
/// </summary>
internal static class HostIcu
{
    /// <summary>
    /// Written into an install whose server did not accept the ICU the probe found (too old, broken,
    /// only half installed): its starts use the fallback without asking. The next deploy asks again.
    /// </summary>
    internal const string UnusableMarkerFile = ".icu-unusable";

    /// <summary>What .NET prints when it finds no ICU (System.Private.CoreLib, <c>LoadICU</c>).</summary>
    internal const string MissingMessage = GlobalizationFallback.MissingIcuMessage;

    /// <summary>
    /// Defines <c>_icu</c>: succeeds when a 64-bit <c>libicuuc.so.N</c> is where the loader looks.
    /// The usual directories by glob (no process started), then <c>LD_LIBRARY_PATH</c>, then the
    /// loader's own cache. <c>/usr/lib</c> itself is asked only where it is the 64-bit directory
    /// (Arch, Alpine): on Fedora and SUSE it holds the 32-bit libraries.
    /// </summary>
    internal const string DefineProbe =
        // _ldc <name pattern>: the loader's cache names a 64-bit one that is still there (the cache outlives a removed file).
        "_ldc() { _l=$({ ldconfig -p 2>/dev/null || /sbin/ldconfig -p 2>/dev/null; } | grep \"$1 ([^)]*64\" | head -n 1 | sed 's/.*=> //'); " +
        "[ -n \"$_l\" ] && [ -e \"$_l\" ]; }; " +
        "_icuf() { for _l in \"$@\"; do [ -e \"$_l\" ] && return 0; done; return 1; }; " +
        "_icu() { " +
        "_icuf /usr/lib64/libicuuc.so.[0-9]* /lib64/libicuuc.so.[0-9]* /usr/lib/\"$(uname -m)\"-linux-gnu/libicuuc.so.[0-9]* && return 0; " +
        "if [ ! -d /usr/lib64 ] || [ -L /usr/lib64 ]; then _icuf /usr/lib/libicuuc.so.[0-9]* && return 0; fi; " +
        "if [ -n \"${LD_LIBRARY_PATH:-}\" ]; then for _l in $(printf '%s' \"$LD_LIBRARY_PATH\" | tr ':' ' '); do " +
        "_icuf \"$_l\"/libicuuc.so.[0-9]* && return 0; done; fi; " +
        "_ldc 'libicuuc[.]so[.][0-9]*'; }; ";

    /// <summary>
    /// Sets <c>$_GENV</c> to the <c>env</c> words a daemon start needs on this host: none with a usable
    /// ICU, <see cref="GlobalizationFallback.LaunchWords"/> without. Expand it unquoted.
    /// </summary>
    /// <param name="installDir">The install the start runs from, as a double-quoted shell expression.</param>
    internal static string LaunchWordsScript(string installDir) =>
        DefineProbe +
        $"_GENV=; if [ -e \"{installDir}/{UnusableMarkerFile}\" ] || ! _icu; then _GENV='{GlobalizationFallback.LaunchWords}'; fi; ";
}
