using System.Globalization;
using BeagleTerm.PowerShell;

namespace BeagleTerm.SessionServer.SmartCd;

/// <summary>One directory a smart <c>cd</c> offers, as the shell function sees it.</summary>
public sealed class SmartCdChoice
{
    public required string Path { get; init; }
    /// <summary>The host the directory is on, as the window's connection key; null for the session's own.</summary>
    public string? Host { get; init; }
    public string? HostLabel { get; init; }
    /// <summary>The other host's transport kind and URI: what the window connects the console to.</summary>
    public string? HostKind { get; init; }
    public string? HostUri { get; init; }
    public required string Source { get; init; }
    public string? Project { get; init; }
    /// <summary>What the user is shown: the path with home as <c>~</c>, prefixed by the host when it is another one.</summary>
    public required string Label { get; init; }
    /// <summary>Why it is offered (project, source, score).</summary>
    public required string Detail { get; init; }
}

/// <summary>The daemon's answer to the words after <c>cd</c>: <c>go</c> (to <see cref="Target"/>), <c>pick</c> or <c>none</c>.</summary>
public sealed class SmartCdAnswer
{
    public required string Verdict { get; init; }
    public SmartCdChoice? Target { get; init; }
    public required SmartCdChoice[] Candidates { get; init; }
}

/// <summary>
/// The smart <c>cd</c>'s door into the runspace (<c>SmartCdFunctions.ps1</c>, docs/features/smart-cd.md). The shell
/// functions pass the words typed and the directory they are in; everything they could mean is decided by the daemon's
/// <see cref="SmartCdEngine"/>. Registered on every host (<c>SessionManagerInstance.CreateHost</c>); with no engine (a
/// test host, a runspace host process) it reports itself disabled and <c>cd</c> is the plain one.
/// </summary>
public sealed class SmartCdPowerShellService
{
    public const string VariableName = "__BeagleSmartCd";
    public const string ScriptFile = "SmartCdFunctions.ps1";

    /// <summary>How long a lookup may hold the command (zoxide is bounded on its own too).</summary>
    internal static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<SmartCdEngine?> _engine;
    private readonly string? _home;

    public SmartCdPowerShellService() : this(() => SmartCdEngine.Current) { }

    internal SmartCdPowerShellService(Func<SmartCdEngine?> engine, string? home = null)
    {
        _engine = engine;
        _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    internal static ServiceRegistration Registration { get; } =
        new(VariableName, new SmartCdPowerShellService(), ScriptFile, "smart-cd");

    /// <summary>Whether <c>cd</c> may look anything up on this host now.</summary>
    public bool Enabled => _engine()?.Enabled == true;

    /// <summary>What <paramref name="words"/> mean from <paramref name="cwd"/>.</summary>
    public SmartCdAnswer Resolve(string[]? words, string? cwd, bool interactive)
    {
        var none = new SmartCdAnswer { Verdict = "none", Candidates = [] };
        if (_engine() is not { } engine) return none;
        var clean = (words ?? []).Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w.Trim()).ToArray();
        if (clean.Length == 0 && !interactive) return none;
        using var cts = new CancellationTokenSource(ResolveTimeout);
        SmartCdResolution resolution;
        try { resolution = engine.ResolveAsync(clean, cwd, interactive, cts.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { return none; }
        return ToAnswer(resolution);
    }

    internal SmartCdAnswer ToAnswer(SmartCdResolution r) => new()
    {
        Verdict = r.Verdict switch { SmartCdVerdict.Go => "go", SmartCdVerdict.Pick => "pick", _ => "none" },
        Target = r.Target is { } t ? ToChoice(t) : null,
        Candidates = r.Candidates.Select(ToChoice).ToArray(),
    };

    private SmartCdChoice ToChoice(SmartCdCandidate c) => new()
    {
        Path = c.Path,
        Host = c.Host?.Key,
        HostLabel = c.Host?.Label,
        HostKind = c.Host?.Kind,
        HostUri = c.Host?.Uri,
        Source = c.Source,
        Project = c.Project,
        Label = c.Host is { } host ? $"{host.Label}:{c.Path}" : Display(c.Path),
        Detail = DetailOf(c),
    };

    private static string DetailOf(SmartCdCandidate c)
    {
        var parts = new List<string>();
        if (c.Project is { } p) parts.Add($"project {p}");
        if (c.Host is { } host) parts.Add($"on {host.Label}");
        parts.Add(c.Source);
        if (c.Score > 0) parts.Add(c.Score.ToString("0.#", CultureInfo.InvariantCulture));
        return string.Join(" · ", parts);
    }

    /// <summary><paramref name="path"/> with the home directory written <c>~</c>.</summary>
    public string Display(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        if (string.IsNullOrEmpty(_home)) return path;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var home = _home.TrimEnd('/', '\\');
        if (string.Equals(path.TrimEnd('/', '\\'), home, comparison)) return "~";
        if (path.Length > home.Length && path.StartsWith(home, comparison) && path[home.Length] is '/' or '\\')
            return "~" + path[home.Length..];
        return path;
    }
}
