using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>
/// The remote hosts that have desktops of their own, kept by the desktop window for the web host
/// (docs/design/web-client/W3-contract.md §3.3.1). Such a host is on no desktop of this computer, so once it had left
/// the recent connections and had no profile, the web host could not know of it.
///
/// <para>
/// <b>Who writes.</b> The desktop window alone, from what a host answered: a listing with desktops records it, an empty
/// one drops it, and a listing that failed says nothing (<see cref="Listed"/>). The web host only reads
/// (<see cref="Uris"/>). So no host is here that the window was never connected to.
/// </para>
/// <para>
/// <b>Removed stays removed.</b> Clearing Recent, or deleting the host's last profile, forgets it. The window may still be
/// connected and list it again a moment later, or after a restart, so what was forgotten is kept too and refuses the
/// listing until the user opens the host again (<see cref="Opened"/>). States: docs/states/remembered-host.md.
/// </para>
/// </summary>
internal sealed class RememberedHosts(SessionStore store)
{
    /// <summary>The UI preference both processes share. Connection URIs and keys, never a credential.</summary>
    internal const string PreferenceKey = "webHost.rememberedHosts";

    /// <summary>At most this many are kept, newest first; the web host watches <see cref="RemoteHostWatch.MaxHosts"/> in all.</summary>
    internal const int MaxRemembered = 64;

    /// <summary>More than one clear can forget: every recent connection there is, and every host here.</summary>
    internal const int MaxForgotten = 512;

    // The key is kept beside the URI: an SSH alias's key holds the port of its Host block, so once the block is gone the
    // URI no longer parses to the key it was recorded under, and the host could not be found to forget it.
    private sealed record Entry(string Key, string Uri);
    private sealed record State(List<Entry> Hosts, List<string> Forgotten);

    /// <summary>The remembered hosts' URIs, the newest first.</summary>
    public IReadOnlyList<string> Uris() => Read().Hosts.Select(h => h.Uri).ToList();

    /// <summary>A host answered which desktops it has.</summary>
    public void Listed(TransportConfig config, bool hasDesktops)
    {
        if (config.ServedByLocalDaemon || config is not { ConnectionKey: { Length: > 0 } key, Uri: { Length: > 0 } uri }) return;
        Change(state =>
        {
            if (!hasDesktops) return state.Hosts.RemoveAll(h => h.Key == key) > 0;
            if (state.Forgotten.Contains(key) || state.Hosts.Any(h => h.Key == key)) return false;
            state.Hosts.Insert(0, new Entry(key, uri));
            return true;
        });
    }

    /// <summary>The user connected to a host or opened something on it: it may be remembered again.</summary>
    public void Opened(string connectionKey) => Change(state => state.Forgotten.Remove(connectionKey));

    /// <summary>The user connected through a profile.</summary>
    public void Opened(ConnectionProfile profile)
    {
        var keys = KeysOf(profile).ToList();
        Change(state => state.Forgotten.RemoveAll(keys.Contains) > 0);
    }

    /// <summary>Clears the recent connections and forgets every host here, and every host that was in them, as one write.</summary>
    public void ClearWithHistory()
    {
        // Parsed before the write: an SSH URI reads the user's SSH config.
        var recent = store.GetRecentHistory(int.MaxValue).Select(h => h.SourceUri).Distinct().Select(KeyOf).OfType<string>().ToList();
        store.InTransaction(() =>
        {
            store.ClearHistory();
            Write(state => Forget(state, [.. state.Hosts.Select(h => h.Key), .. recent]));
        });
    }

    /// <summary>Forgets the hosts that a profile named <paramref name="before"/> and none names <paramref name="after"/>.</summary>
    public void ForgetWithoutProfile(IEnumerable<ConnectionProfile> before, IEnumerable<ConnectionProfile> after)
    {
        var gone = before.SelectMany(KeysOf).Except(after.SelectMany(KeysOf)).ToList();
        if (gone.Count > 0) Change(state => Forget(state, gone));
    }

    private static bool Forget(State state, IReadOnlyCollection<string> keys)
    {
        var changed = state.Hosts.RemoveAll(h => keys.Contains(h.Key)) > 0;
        foreach (var key in keys)
        {
            if (state.Forgotten.Contains(key)) continue;
            state.Forgotten.Insert(0, key);
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Changes the list when <paramref name="change"/> says it does. Read first without the database's write lock, since
    /// nearly every listing changes nothing; then read and written in one transaction, since two windows share the store.
    /// </summary>
    private void Change(Func<State, bool> change)
    {
        if (change(Read())) store.InTransaction(() => Write(change));
    }

    /// <summary>The read and the write, inside the caller's transaction.</summary>
    private void Write(Func<State, bool> change)
    {
        var state = Read();
        if (!change(state)) return;
        var kept = new State(state.Hosts.Take(MaxRemembered).ToList(), state.Forgotten.Take(MaxForgotten).ToList());
        store.SetUiPreference(PreferenceKey, JsonSerializer.Serialize(kept));
    }

    private State Read()
    {
        if (store.GetUiPreference(PreferenceKey) is { Length: > 0 } json)
        {
            try
            {
                if (JsonSerializer.Deserialize<State>(json) is { Hosts: not null, Forgotten: not null } state) return state;
            }
            catch (JsonException) { }
            DiagnosticLog.Log("[RememberedHosts] the stored list could not be read; starting an empty one");
        }
        return new State([], []);
    }

    private static string? KeyOf(string? uri) => KeyOf(() => TransportConfig.Parse(uri));

    /// <summary>
    /// Every key a profile's host can be listed under. A listing parses the profile's URI, and for a profile made by hand
    /// that names an SSH alias the parse fills in what the Host block says (its user), which the profile alone does not know.
    /// </summary>
    private static IEnumerable<string> KeysOf(ConnectionProfile profile) =>
        new[]
        {
            KeyOf(() => TransportConfigProfileFactory.FromProfile(profile)),
            KeyOf(() => TransportConfig.Parse(TransportConfigProfileFactory.FromProfile(profile)?.Uri)),
        }.OfType<string>().Distinct();

    /// <summary>The key of a host with a session server of its own; null for any other record, and for one that does not parse.</summary>
    private static string? KeyOf(Func<TransportConfig?> read)
    {
        try { return read() is { ServedByLocalDaemon: false } config ? config.ConnectionKey : null; }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or IOException) { return null; }
    }
}
