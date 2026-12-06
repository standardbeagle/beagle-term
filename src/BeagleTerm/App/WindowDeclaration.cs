namespace BeagleTerm.App;

/// <summary>
/// How this GUI backend declares itself to a session server: always a window (<c>window: true</c>), and
/// <c>remote: true</c> beside it when it is the web host relaying the user's other devices
/// (<see cref="MessageRouterOptions.RemoteWindow"/>). The daemon then keeps the acts that must happen in
/// front of the computer — secret approvals, window.call, forwarded desktop edits, releasing another's
/// lease as the user — for the local window (<c>ServerClient.IsLocalWindow</c>).
///
/// <para>
/// Every request that declares a window builds its flag here, so a backend can never say <c>window</c>
/// without also saying where it is. <c>WindowDeclarationInvariantTests</c> fails on a <c>window = true</c>
/// written anywhere else in the GUI backend.
/// </para>
/// </summary>
internal sealed class WindowDeclaration
{
    /// <summary>The desktop window on this computer.</summary>
    public static WindowDeclaration Local { get; } = new(remote: false);

    /// <summary>The web host: a window on another of the user's devices.</summary>
    public static WindowDeclaration Remote { get; } = new(remote: true);

    private WindowDeclaration(bool remote) => IsRemote = remote;

    public bool IsRemote { get; }

    public static WindowDeclaration For(bool remote) => remote ? Remote : Local;

    /// <summary>Adds the declaration to <paramref name="args"/> and returns it.</summary>
    public Dictionary<string, object?> Into(Dictionary<string, object?> args)
    {
        args["window"] = true;
        if (IsRemote) args["remote"] = true;
        else args.Remove("remote");
        return args;
    }

    /// <summary>A fresh parameter object holding only the declaration.</summary>
    public Dictionary<string, object?> Params() => Into(new Dictionary<string, object?>(StringComparer.Ordinal));
}
