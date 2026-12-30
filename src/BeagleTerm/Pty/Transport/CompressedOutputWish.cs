using BeagleTerm.App;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Whether this window asks a host for compressed output (<see cref="BeagleTerm.Terminal.CompressedOutput"/>). The host's session server
/// decides: an older one, or one whose user switched it off, goes on sending plain output. Asked once for each connection, when
/// it begins: a health check must not wait for this window's own database.
/// </summary>
internal sealed class CompressedOutputWish
{
    /// <summary>Where the page keeps the setting (settings.svelte.ts): "0" is off.</summary>
    internal const string PreferenceKey = "settings.console.compressOutput";

    private volatile bool _unreadable;

    /// <summary>The user's setting. Read on the thread that makes the connection.</summary>
    internal Func<bool> Setting { get; set; } = static () => true;

    internal bool Asked
    {
        get
        {
            if (_unreadable) return false;
            try { return Setting(); }
            catch (Exception ex)
            {
                // The host must be reached all the same.
                DiagnosticLog.Log($"the compressed output setting could not be read ({ex.GetType().Name}); asking for plain output");
                return false;
            }
        }
    }

    /// <summary>Output came that could not be read. Its connection ends, and the next ones ask for plain output until this window restarts.</summary>
    internal void GiveUp() => _unreadable = true;
}
