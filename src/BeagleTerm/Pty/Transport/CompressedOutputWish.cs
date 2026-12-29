namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Whether this window asks a host for compressed output (<see cref="BeagleTerm.Terminal.CompressedOutput"/>). The host's session server
/// decides: an older one, or one whose user switched it off, goes on sending plain output. Asked at every <c>health</c> request, so a
/// changed setting counts from a connection's next one.
/// </summary>
internal sealed class CompressedOutputWish
{
    /// <summary>Where the page keeps the setting (settings.svelte.ts): "0" is off.</summary>
    internal const string PreferenceKey = "settings.console.compressOutput";

    private volatile bool _unreadable;

    /// <summary>The user's setting. Read on the thread that sends the request.</summary>
    internal Func<bool> Setting { get; set; } = static () => true;

    internal bool Asked => !_unreadable && Setting();

    /// <summary>Output came that could not be read. Its connection ends, and the next ones ask for plain output until this window restarts.</summary>
    internal void GiveUp() => _unreadable = true;
}
