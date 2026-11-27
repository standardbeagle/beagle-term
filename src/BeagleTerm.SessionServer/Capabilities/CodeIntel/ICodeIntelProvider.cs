using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.CodeIntel;

/// <summary>A provider's verdict on a root (or, for a null root, on this host at all).</summary>
public sealed record CodeIntelProbe(bool Available, string? Reason = null, string? Hint = null)
{
    public static CodeIntelProbe Yes { get; } = new(true);
    public static CodeIntelProbe No(string reason, string hint) => new(false, reason, hint);
}

/// <summary>
/// A code-intelligence provider: something on the daemon's host that can answer questions about a
/// project root. lci is the first (<see cref="Lci.LciProvider"/>); an LSP bridge, ctags or a cloud
/// indexer is another class implementing this, registered in <see cref="CodeIntelRegistry.ForHost"/>.
/// Nothing outside the adapter sees the provider's own types: every method answers in the
/// <c>BeagleTerm.Capabilities</c> shapes, so a new provider changes neither the wire, the GUI nor
/// the frontend.
///
/// <para>
/// Contract for implementers:
/// <list type="bullet">
/// <item>Paths in answers are root-relative and '/'-separated (<see cref="CodeRoot.Relativize"/>);
/// a hit outside the root is dropped.</item>
/// <item>"Nothing to answer with" is an answer: return <see cref="CodeIntelUnavailableAnswer"/>
/// (or the typed answer with <c>Available = false</c>) with a <see cref="CodeIntelReasons"/> reason.
/// Return <see cref="CodeIntelReasons.Unsupported"/> for an operation this provider's installed
/// version lacks — the registry then tries the next provider.</item>
/// <item>A provider that was reached and failed throws <see cref="CodeIntelProviderException"/>
/// with an allowlisted message. Never put the provider's own error text in an answer.</item>
/// <item>Paths named by the caller arrive already contained (<see cref="CodeRoot.Contain"/>).</item>
/// <item>Calls arrive concurrently, from any client; per-root state must be safe for that.</item>
/// </list>
/// </para>
/// </summary>
public interface ICodeIntelProvider
{
    /// <summary>Stable id (<c>lci</c>), used in configuration and reported as <c>provider</c>.</summary>
    string Id { get; }

    string DisplayName { get; }

    /// <summary>The <see cref="CodeIntelOperations"/> this provider implements.</summary>
    IReadOnlyList<string> Operations { get; }

    /// <summary>The <see cref="CodeSearchModes"/> its search implements.</summary>
    IReadOnlyList<string> SearchModes { get; }

    /// <summary>
    /// Whether this provider can serve <paramref name="root"/> — or, for null, whether it is usable
    /// on this host at all (installed). Cheap: called on every request and every capabilities.list.
    /// </summary>
    Task<CodeIntelProbe> ProbeAsync(CodeRoot? root, CancellationToken cancellationToken);

    /// <summary>The index state for the root, starting the index when <paramref name="start"/>.</summary>
    Task<CodeStatusResponse> StatusAsync(CodeRoot root, bool start, CancellationToken cancellationToken);

    Task<CodeIntelAnswer> SearchAsync(CodeRoot root, CodeSearchQuery query, CancellationToken cancellationToken);
    Task<CodeIntelAnswer> SymbolsAsync(CodeRoot root, CodeSymbolsQuery query, CancellationToken cancellationToken);
    Task<CodeIntelAnswer> OutlineAsync(CodeRoot root, string path, CancellationToken cancellationToken);
    Task<CodeIntelAnswer> DefinitionAsync(CodeRoot root, string symbol, int max, CancellationToken cancellationToken);
    Task<CodeIntelAnswer> ReferencesAsync(CodeRoot root, string symbol, int max, CancellationToken cancellationToken);
    Task<CodeIntelAnswer> SummaryAsync(CodeRoot root, CodeSummaryQuery query, CancellationToken cancellationToken);
    Task<CodeIntelAnswer> ModulesAsync(CodeRoot root, CodeModulesQuery query, CancellationToken cancellationToken);
}

/// <summary>A validated search: contained paths, bounded max, a known mode.</summary>
public sealed record CodeSearchQuery(string Query, string Mode, IReadOnlyList<string> Paths, int Max, bool IgnoreCase);

public sealed record CodeSymbolsQuery(string? Query, string? Kind, int Max);

/// <summary>A summary of <c>Path</c> (null: the root), modules <c>Depth</c> levels deep, at most <c>MaxModules</c> of them.</summary>
public sealed record CodeSummaryQuery(string? Path, int? Depth = null, int? MaxModules = null);

public sealed record CodeModulesQuery(int? Depth, string? Path, IReadOnlyList<string> Kinds);
