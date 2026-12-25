using System.Collections.Concurrent;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// The hosts whose older session server the user chose to keep ("Keep older server"), by connection key. The choice stands until they
/// ask for the upgrade, or either build is another; no upgrade starts by itself meanwhile. One made while the host was not connected is
/// still to be told to its server, which may hold the plan of the upgrade that was cancelled. Model: kept-older-server.kdl.
/// </summary>
internal sealed class KeptServers
{
    /// <param name="Builds">Null: chosen while the host was away. It is for whatever older server is found there next.</param>
    /// <param name="Untold">The host's server has not heard of it.</param>
    private sealed record Choice((string? Server, string? Build)? Builds, bool Untold);

    private readonly ConcurrentDictionary<string, Choice> _choices = new();

    private static (string? Server, string? Build) BuildsOf(OlderServerNotice notice) => (notice.RemoteVersion, notice.LocalVersion);

    /// <summary>Kept, on a host that is connected: whoever calls this tells its server.</summary>
    public void Keep(string key, OlderServerNotice notice) => _choices[key] = new(BuildsOf(notice), Untold: false);

    /// <summary>Kept, on a host that is away.</summary>
    public void KeepWhileAway(string key) => _choices[key] = new(null, Untold: true);

    /// <summary>The server could not be told. Nothing when the user has asked for the upgrade since.</summary>
    public void CouldNotTell(string key)
    {
        while (_choices.TryGetValue(key, out var choice) && !_choices.TryUpdate(key, choice with { Untold = true }, choice)) { }
    }

    public bool IsKept(string key, OlderServerNotice notice)
        => _choices.TryGetValue(key, out var choice) && (choice.Builds is not { } builds || builds == BuildsOf(notice));

    /// <summary>True for the one caller that is to tell the server on this connection.</summary>
    public bool TakeUntold(string key, OlderServerNotice notice)
        => _choices.TryGetValue(key, out var choice) && choice.Untold && (choice.Builds is not { } builds || builds == BuildsOf(notice))
            && _choices.TryUpdate(key, new(BuildsOf(notice), Untold: false), choice);

    public void Forget(string key) => _choices.TryRemove(key, out _);
}
