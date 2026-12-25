using System.Globalization;
using System.Management.Automation.Remoting;
using System.Management.Automation.Runspaces;
using System.Text.RegularExpressions;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.PowerShell.Remoting;

/// <summary>
/// How long a host keeps a WinRM session, and what runs in it, once nobody is connected to it. A client may ask;
/// the host's maximum wins. Always built from what the host granted, never from the request.
/// </summary>
/// <param name="GrantedSeconds">What this session got.</param>
/// <param name="AskedSeconds">What the connection asks for.</param>
/// <param name="MaximumSeconds">The most the host allows.</param>
public sealed partial record PsRemoteIdleLimit(int GrantedSeconds, int AskedSeconds, int MaximumSeconds)
{
    /// <summary>"The requested IdleTimeout of … is outside the allowed range" (0x803381F2).</summary>
    internal const int OutsideAllowedRange = unchecked((int)0x803381F2);

    /// <summary>The SDK's "use the host's own default".</summary>
    internal const int HostDefault = -1;

    /// <summary>The host allows less than the connection asks for: only its administrator can change that.</summary>
    public bool Capped => MaximumSeconds < AskedSeconds;

    /// <summary>What to tell the user, as a sentence about <paramref name="host"/>.</summary>
    public string Sentence(string host) =>
        $"{host} keeps this session for {Duration(GrantedSeconds)} after a lost connection" +
        (Capped ? $". It allows no more than {Duration(MaximumSeconds)}; BeagleTerm asked for {Duration(AskedSeconds)}." : ".");

    /// <summary>What <paramref name="runspace"/> was granted; null over SSH, which keeps nothing, or when the SDK doesn't say.</summary>
    internal static PsRemoteIdleLimit? Of(Runspace runspace, PsRemoteTransportConfig config) =>
        runspace.ConnectionInfo is WSManConnectionInfo { IdleTimeout: > 0 } info
            ? new(info.IdleTimeout / 1000,
                config.IdleTimeoutSeconds ?? PsRemoteTransportConfig.DefaultIdleTimeoutSeconds,
                info.MaxIdleTimeout / 1000)
            : null;

    /// <summary>
    /// The idle limit in milliseconds to ask for after <paramref name="failure"/> refused
    /// <paramref name="refused"/>: the maximum its text names, else the host's default. Null when the failure is
    /// about something else. The code decides, because the text is in the host's language; only its numbers are read.
    /// </summary>
    internal static int? NextRequest(Exception failure, int refused)
    {
        var code = (failure as PSRemotingTransportException ?? failure.InnerException as PSRemotingTransportException)?.ErrorCode;
        return code == OutsideAllowedRange && refused != HostDefault ? AllowedBelow(refused, failure.Message) : null;
    }

    internal static int AllowedBelow(int refused, string text) => Numbers().Matches(text)
        .Select(m => m.Value.Split(',', '.', '\'', '\u2019', '\u00A0', '\u202F'))
        .Where(groups => !IsAddress(groups))
        .Select(groups => int.TryParse(string.Concat(groups), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
        .Where(n => n >= PsRemoteTransportConfig.MinIdleTimeoutSeconds * 1000 && n < refused)
        .DefaultIfEmpty(HostDefault).Max();

    /// <summary>Four groups that can each be a byte: 10.100.200.100, not 1.209.600.000.</summary>
    private static bool IsAddress(string[] groups) =>
        groups.Length == 4 && groups.All(g => byte.TryParse(g, out var b) && b.ToString(CultureInfo.InvariantCulture) == g);

    // Whole numbers standing alone: not a part of an address, a host name or an error code. "Alone" is judged by
    // ASCII letters only, because Japanese and Chinese set no space between a number and the words around it.
    // The digits may be in groups of three, by the separators Windows' languages use.
    [GeneratedRegex(@"(?<![A-Za-z0-9_.\-])(?:[0-9]{1,3}([,.'\u2019\u00A0\u202F])[0-9]{3}(?:\1[0-9]{3})*|[0-9]+)(?![A-Za-z0-9_\-]|\.[A-Za-z0-9_])")]
    private static partial Regex Numbers();

    /// <summary>A length of time in its largest one or two units: "24 hours", "7 days", "1 hour 30 minutes".</summary>
    internal static string Duration(int seconds)
    {
        static string Unit(int n, string name) => n == 1 ? $"1 {name}" : $"{n} {name}s";
        var t = TimeSpan.FromSeconds(seconds);
        var (big, small) = t.TotalDays >= 2 ? (Unit(t.Days, "day"), t.Hours > 0 ? Unit(t.Hours, "hour") : null)
            : t.TotalHours >= 1 ? (Unit((int)t.TotalHours, "hour"), t.Minutes > 0 ? Unit(t.Minutes, "minute") : null)
            : t.TotalMinutes >= 1 ? (Unit(t.Minutes, "minute"), t.Seconds > 0 ? Unit(t.Seconds, "second") : null)
            : (Unit(t.Seconds, "second"), null);
        return small is null ? big : $"{big} {small}";
    }
}
