using BeagleTerm.Pty.Transport;

namespace BeagleTerm.PowerShell.Remoting;

/// <summary>What on the other computer rules a terminal out, whatever BeagleTerm does.</summary>
public enum PsRemoteTerminalObstacle
{
    /// <summary>Remoting over SSH keeps nothing across a drop, and the host already answers plain SSH.</summary>
    SshTransport,
    /// <summary>The endpoint takes listed commands only (JEA, NoLanguage): no script can start a terminal.</summary>
    CommandsOnly,
    /// <summary>Scripts run, but not with full language: Windows calls are refused.</summary>
    LimitedLanguage,
    /// <summary>Windows before the one that brought ConPTY.</summary>
    WindowsTooOld,
}

/// <summary>
/// Whether a remoting endpoint could host a terminal, judged by what the connect already read from it. Nothing is
/// compiled or started there to find out. It explains a rule and never looks for a way round it.
/// </summary>
/// <param name="Obstacle">What is in the way.</param>
/// <param name="Sentence">What it is, who set it, and what goes on working.</param>
public sealed record PsRemoteTerminalBlock(PsRemoteTerminalObstacle Obstacle, string Sentence)
{
    /// <summary>Windows 10 1809 and Windows Server 2019: the first with CreatePseudoConsole.</summary>
    internal const int FirstBuildWithConPty = 17763;

    /// <summary>The endpoint a WinRM connection that names none reaches.</summary>
    private const string StockEndpoint = "Microsoft.PowerShell";

    /// <summary>
    /// What is known to be in the way, or null when nothing is. Null is no promise: a host may still refuse the
    /// terminal when it is started, and an unknown language mode or build is not held against it.
    /// </summary>
    public static PsRemoteTerminalBlock? For(PsRemoteTransportConfig config, string? languageMode, bool commandsOnly, int? windowsBuild)
    {
        var host = config.HostLabel;
        var endpoint = string.IsNullOrEmpty(config.ConfigurationName) ? StockEndpoint : config.ConfigurationName;
        if (config.EffectiveTransport == PsRemoteTransport.Ssh)
            return new(PsRemoteTerminalObstacle.SshTransport,
                $"This connection runs PowerShell remoting over SSH, so {host} already accepts SSH.");
        if (commandsOnly)
            return new(PsRemoteTerminalObstacle.CommandsOnly,
                $"{host} would refuse one too: its endpoint {endpoint} runs only the commands its administrator listed. " +
                "Those go on working.");
        if (languageMode is not null && !languageMode.Equals("FullLanguage", StringComparison.OrdinalIgnoreCase))
            return new(PsRemoteTerminalObstacle.LimitedLanguage,
                $"{host} would refuse one too: PowerShell runs in {languageMode} mode there, set by the administrator of the " +
                $"endpoint {endpoint} or by an app control rule (AppLocker, App Control for Business). " +
                "Ordinary commands go on working.");
        if (windowsBuild < FirstBuildWithConPty)
            return new(PsRemoteTerminalObstacle.WindowsTooOld,
                $"{host} could not host one either: it runs Windows build {windowsBuild}, and Windows has had the part this " +
                $"needs (ConPTY) since build {FirstBuildWithConPty} (Windows 10 1809, Windows Server 2019). " +
                "Ordinary commands go on working.");
        return null;
    }

    /// <summary>
    /// The Windows build from <c>$PSVersionTable</c>: <c>BuildVersion</c> in Windows PowerShell ("10.0.17763.1"), the end of
    /// <c>OS</c> in PowerShell 7 ("Microsoft Windows 10.0.26100"). Null when neither says.
    /// </summary>
    internal static int? WindowsBuild(string? buildVersion, string? os)
    {
        const string windows = "Microsoft Windows ";
        var text = buildVersion ?? (os?.StartsWith(windows, StringComparison.Ordinal) == true ? os[windows.Length..] : null);
        return Version.TryParse(text, out var version) && version.Build >= 0 ? version.Build : null;
    }
}
