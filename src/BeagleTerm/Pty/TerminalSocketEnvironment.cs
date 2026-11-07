namespace BeagleTerm.Pty;

/// <summary>
/// The environment that tells a program in a local terminal how to reach that terminal's socket. The app
/// has always exported <c>BEAGLE_SOCKET</c>/<c>BEAGLE_KEY</c>; the SDK clients (C, .NET, Go, Python) read
/// <c>BEAGLE_TERMINAL_SOCKET</c>/<c>BEAGLE_TERMINAL_AUTH</c>. Both spellings are exported, so an SDK client
/// started in a terminal works without the caller bridging the names.
/// </summary>
internal static class TerminalSocketEnvironment
{
    public static void Apply(IDictionary<string, string> environment, string socketPath, string authKey, string sessionId)
    {
        environment["BEAGLE_SOCKET"] = socketPath;
        environment["BEAGLE_KEY"] = authKey;
        environment["BEAGLE_TERMINAL_SOCKET"] = socketPath;
        environment["BEAGLE_TERMINAL_AUTH"] = authKey;
        environment["BEAGLE_SESSION"] = sessionId;
    }
}
