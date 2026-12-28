namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Files, repositories, folders or agents were asked for on a host this config reaches for commands only
/// (<see cref="TransportConfig.HostWorkRefusal"/>). Raised instead of asking the session server that carries the
/// commands: that one runs on another computer, where the same path is another file.
/// The message is the config's own sentence, never the thrower's, so it may be shown as it is.
/// </summary>
public sealed class HostWorkUnavailableException : Exception
{
    /// <summary>The <c>code</c> an error reply carries for this refusal.</summary>
    public const string Code = "host-work-unavailable";

    private HostWorkUnavailableException(string refusal) : base(refusal) { }

    /// <summary>Throws when <paramref name="config"/>'s session server is not on the host it reaches.</summary>
    public static void ThrowIfRefused(TransportConfig config)
    {
        if (config.HostWorkRefusal is { } refusal) throw new HostWorkUnavailableException(refusal);
    }
}
