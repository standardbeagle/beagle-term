using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Fleet;

internal sealed partial class FleetRpcHandler
{
    /// <summary>tman's store on this host; tests replace it.</summary>
    internal Func<string> TmanStore { get; set; } = WindowKeyFile.Store;

    /// <summary>
    /// <c>fleet.windowKey {publicKey}</c> → <c>{state: "added" | "present" | "other" | "not-private" | "unusable" | "no-tman"}</c>: the desktop window
    /// hands this host the public half of the key it signs the user's requests with (<see cref="WindowKeyFile"/>). Only the first is
    /// taken; a window whose key is not the host's is told so and tells the user.
    /// </summary>
    private async Task HandleWindowKey(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        // It has said that it is a window before (desktop.subscribe): this request alone does not make it one.
        if (!client.IsLocalWindow || CallerIdentity.Of(client, request).ProcessId is not null)
        { await FailAsync(client, request, "no-identity", ct); return; }
        if (WindowKeyFile.Canonical(request.GetStringParam("publicKey")) is not { } key) { await FailAsync(client, request, "bad-request", ct); return; }
        WindowKeyState state;
        try { state = WindowKeyFile.Offer(TmanStore(), key); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"[fleet] a window's key could not be put in: {ex.GetType().Name}: {ex.Message}");
            await FailAsync(client, request, "failed", ct);
            return;
        }
        if (state is WindowKeyState.Added or WindowKeyState.Other or WindowKeyState.NotPrivate or WindowKeyState.Unusable)
            ServerLog.Log($"[fleet] window key {WindowKeyFile.Fingerprint(key)} from client {client.Id}: {WordFor(state)}");
        await client.ReplyAsync(request, new { state = WordFor(state) }, ct).ConfigureAwait(false);
    }

    private static string WordFor(WindowKeyState state) => state switch
    {
        WindowKeyState.Added => "added",
        WindowKeyState.Present => "present",
        WindowKeyState.Other => "other",
        WindowKeyState.NotPrivate => "not-private",
        WindowKeyState.Unusable => "unusable",
        _ => "no-tman",
    };
}
