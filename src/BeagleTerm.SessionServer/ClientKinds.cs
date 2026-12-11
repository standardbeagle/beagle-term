namespace BeagleTerm.SessionServer;

/// <summary>
/// Which kind of client the user acted on, as the daemon records it on what the act resolved (a post's
/// <see cref="Posts.PostResolved.On"/>, a consent's <see cref="UserConsent.Answer.On"/>) and every client renders it:
/// "Answered on the desktop". The daemon knows it from the connection itself — a local window (the desktop app's
/// bridge) or a remote one (the web host relaying a phone or another browser) — never from anything a client says.
/// </summary>
internal static class ClientKinds
{
    /// <summary>The BeagleTerm window on the computer.</summary>
    internal const string Desktop = "desktop";

    /// <summary>The web client (a paired phone or another browser), relayed by the web host.</summary>
    internal const string Web = "web";

    /// <summary>What a connection is, for the record; null for a connection that is not the user's (a terminal, a CLI).</summary>
    internal static string? Of(ServerClient client) =>
        !client.IsWindow ? null : client.IsLocalWindow ? Desktop : Web;

    /// <summary>The words a refusal uses: "on the desktop", "on the web client", or "elsewhere".</summary>
    internal static string Where(string? on) => on switch
    {
        Desktop => "on the desktop",
        Web => "on the web client",
        _ => "elsewhere",
    };
}
