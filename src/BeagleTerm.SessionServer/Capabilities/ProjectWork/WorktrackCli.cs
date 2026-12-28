namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>Worktrack's own command line on this host; tests fake it.</summary>
internal interface IWorktrackCli
{
    /// <summary>Asks one read verb with its JSON arguments. Null when <c>worktrack</c> is not on this host or could not be started.</summary>
    Task<CliAnswer?> CallAsync(string verb, string arguments, CancellationToken ct);

    /// <summary>The address of the server's web pages, null when this host's worktrack names none.</summary>
    string? Web { get; }
}

/// <summary>
/// Runs <c>worktrack call</c> with this host's own worktrack settings and login. BeagleTerm never reads the token: it only
/// says which file worktrack keeps it in, and only when nothing else names one.
/// </summary>
internal sealed class WorktrackCli : IWorktrackCli
{
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);
    internal const int MaxConfigBytes = 256 * 1024;
    internal const string TokenFileVariable = "WORKTRACK_TOKEN_FILE";

    private static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "worktrack2");

    public Task<CliAnswer?> CallAsync(string verb, string arguments, CancellationToken ct)
    {
        var environment = new Dictionary<string, string>();
        if (TokenFile() is { } token) environment[TokenFileVariable] = token;
        return HostCli.RunAsync(HostCli.Find("worktrack"), ["call", "--author", "beagleterm", verb, arguments], environment, Budget, ct);
    }

    /// <summary>The file this host's worktrack keeps its token in, for a program that is to use it. Null when something names one already, or there is none.</summary>
    internal static string? TokenFile()
    {
        var token = Path.Combine(ConfigDirectory, "token");
        return string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TokenFileVariable)) && File.Exists(token) ? token : null;
    }

    public string? Web => ServerAddress();

    /// <summary>The server this host's worktrack uses, which serves its web pages too; null when it names none.</summary>
    internal static string? ServerAddress()
    {
        if (Environment.GetEnvironmentVariable("WORKTRACK_SERVER") is { Length: > 0 } named) return WebAddress(named);
        try
        {
            var config = new FileInfo(Path.Combine(ConfigDirectory, "host.kdl"));
            return !config.Exists || config.Length > MaxConfigBytes ? null : ServerIn(File.ReadLines(config.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The address in the line <c>server "https://…"</c>.</summary>
    internal static string? ServerIn(IEnumerable<string> config)
    {
        foreach (var line in config)
        {
            var parts = line.Trim().Split('"');
            if (parts.Length >= 3 && parts[0].TrimEnd() == "server") return WebAddress(parts[1]);
        }
        return null;
    }

    /// <summary>It becomes a link: only a web address, and without a name or password in it.</summary>
    private static string? WebAddress(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Path).TrimEnd('/') : null;
}
