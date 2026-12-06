using System.Collections.Frozen;

namespace BeagleTerm.App;

/// <summary>
/// Which inbound message types a router's dispatcher will run at all. The desktop window's router allows
/// every type (<see cref="AllowAll"/>). The web host's is deny-by-default (<see cref="Allow"/>): a type
/// not on its list is refused before any handler — or the fallback handler, which would otherwise take
/// every <c>plugin:*</c> message and anything no handler claims — sees it.
///
/// <para>
/// The check sits in <see cref="MessageDispatcher"/> ahead of the built-in <c>rpc:cancel</c>, the
/// registered handlers and the fallback, so there is no path around it. A refusal is a structured
/// <c>forbidden</c> error carrying the request's ids, never the reason in any more detail.
/// </para>
/// </summary>
public sealed class MessageGate
{
    private readonly FrozenSet<string>? _allowed;

    private MessageGate(FrozenSet<string>? allowed) => _allowed = allowed;

    /// <summary>Every type passes: the desktop window, which is the user at the computer.</summary>
    public static MessageGate AllowAll { get; } = new(null);

    /// <summary>Only <paramref name="types"/> pass; everything else, the unknown included, is refused.</summary>
    public static MessageGate Allow(IEnumerable<string> types) =>
        new(types.ToFrozenSet(StringComparer.Ordinal));

    /// <summary>Whether a message of <paramref name="type"/> may be dispatched.</summary>
    public bool Allows(string type) => _allowed is null || _allowed.Contains(type);

    /// <summary>Whether this gate allows every type (no list).</summary>
    public bool AllowsEverything => _allowed is null;

    /// <summary>The types allowed, or null for every type. Diagnostics and tests.</summary>
    public IReadOnlyCollection<string>? AllowedTypes => _allowed;
}
