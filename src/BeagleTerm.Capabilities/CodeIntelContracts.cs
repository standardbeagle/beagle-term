using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// JSON-RPC methods of the code-intelligence capability. Every one takes <c>root</c>: the project
/// root on the daemon's host, an absolute path the daemon resolves and holds every other path to.
/// The answers are BeagleTerm's own shapes — a provider (lci today; an LSP bridge, ctags or a cloud
/// indexer tomorrow) is an adapter behind them, and none of its types cross the wire.
/// </summary>
public static class CodeIntelCapabilityMethods
{
    public const string Status = "code.status";
    public const string Search = "code.search";
    public const string Symbols = "code.symbols";
    public const string Outline = "code.outline";
    public const string Definition = "code.definition";
    public const string References = "code.references";
    public const string Summary = "code.summary";
    public const string Modules = "code.modules";

    public static IReadOnlyList<string> All { get; } =
        [Status, Search, Symbols, Outline, Definition, References, Summary, Modules];
}

/// <summary>The operations a provider may offer, as advertised in <see cref="CodeIntelProviderDescriptor.Operations"/>.</summary>
public static class CodeIntelOperations
{
    public const string Search = "search";
    public const string Symbols = "symbols";
    public const string Outline = "outline";
    public const string Definition = "definition";
    public const string References = "references";
    public const string Summary = "summary";
    public const string Modules = "modules";

    public static IReadOnlyList<string> All { get; } =
        [Search, Symbols, Outline, Definition, References, Summary, Modules];
}

/// <summary><c>code.search</c> modes. A provider advertises the ones it implements.</summary>
public static class CodeSearchModes
{
    public const string Literal = "literal";
    public const string Regex = "regex";
    public const string Semantic = "semantic";

    public static IReadOnlyList<string> All { get; } = [Literal, Regex, Semantic];
}

/// <summary>
/// Why an answer is <c>available: false</c>. These are the only reasons that cross the wire, so a
/// client can switch on them; the human sentence is <see cref="CodeIntelAnswer.Hint"/>.
/// A not-applicable answer is a SUCCESSFUL reply, never an RPC error: "this root has no index" is a
/// fact about the root, not a failure of the request.
/// </summary>
public static class CodeIntelReasons
{
    /// <summary>No provider is installed or enabled on this host.</summary>
    public const string NoProvider = "noProvider";
    /// <summary>A provider exists but cannot serve this root (its server would not start, …).</summary>
    public const string ProviderUnavailable = "providerUnavailable";
    /// <summary>The index for this root is still being built.</summary>
    public const string Indexing = "indexing";
    /// <summary>No available provider implements this operation (or this provider's version lacks it).</summary>
    public const string Unsupported = "unsupported";
    /// <summary>No available provider implements the requested search mode.</summary>
    public const string UnsupportedMode = "unsupportedMode";
    /// <summary>The named path (or search scope) matches no indexed file.</summary>
    public const string NotIndexed = "notIndexed";
    /// <summary>The provider declined for a reason of its own (its answer said available:false).</summary>
    public const string ProviderDeclined = "providerDeclined";

    public static IReadOnlySet<string> AllowList { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        NoProvider, ProviderUnavailable, Indexing, Unsupported, UnsupportedMode, NotIndexed, ProviderDeclined,
    };
}

/// <summary>Error codes of the code-intelligence capability (JSON-RPC server-error range).</summary>
public static class CodeIntelErrors
{
    /// <summary>The provider was reached but failed to answer. The message is allowlisted, never the provider's text.</summary>
    public const int ProviderFailed = -32040;
}

/// <summary>
/// One provider, as <c>capabilities.list</c> reports it under the <c>codeintel</c> capability's
/// details and <c>code.status</c> reports it per root. Clients feature-detect on
/// <see cref="Operations"/> and <see cref="SearchModes"/>.
/// </summary>
public sealed record CodeIntelProviderDescriptor(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("operations")] IReadOnlyList<string> Operations,
    [property: JsonPropertyName("searchModes")] IReadOnlyList<string> SearchModes,
    [property: JsonPropertyName("available")] bool? Available = null,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("hint")] string? Hint = null);

// ---- requests ---------------------------------------------------------------------------------

/// <summary>Base of every request: the project root, absolute, on the daemon's host.</summary>
public record CodeRootRequest([property: JsonPropertyName("root")] string Root);

/// <summary><c>code.status</c>. <c>Start</c> (default true) lets the provider start its index for the root.</summary>
public sealed record CodeStatusRequest(string Root, bool? Start = null) : CodeRootRequest(Root);

/// <summary>
/// <c>code.search</c>: <c>Query</c> in <c>Mode</c> (default literal), optionally scoped to
/// root-relative <c>Paths</c> (a file or a directory prefix each), at most <c>Max</c> hits.
/// </summary>
public sealed record CodeSearchRequest(
    string Root,
    string Query,
    string? Mode = null,
    IReadOnlyList<string>? Paths = null,
    int? Max = null,
    bool? IgnoreCase = null) : CodeRootRequest(Root);

/// <summary><c>code.symbols</c>: symbols whose name matches <c>Query</c>, of <c>Kind</c> (function, class, method, …).</summary>
public sealed record CodeSymbolsRequest(string Root, string? Query = null, string? Kind = null, int? Max = null)
    : CodeRootRequest(Root);

/// <summary><c>code.outline</c>: the symbols of one root-relative file.</summary>
public sealed record CodeOutlineRequest(string Root, string Path) : CodeRootRequest(Root);

/// <summary><c>code.definition</c> / <c>code.references</c>: one symbol name.</summary>
public sealed record CodeSymbolRequest(string Root, string Symbol, int? Max = null) : CodeRootRequest(Root);

/// <summary><c>code.summary</c>: the whole root, or one root-relative subtree.</summary>
public sealed record CodeSummaryRequest(string Root, string? Path = null, int? Depth = null, int? MaxModules = null)
    : CodeRootRequest(Root);

/// <summary><c>code.modules</c>: the module graph, <c>Depth</c> directory levels deep, under <c>Path</c>, with edge <c>Kinds</c> (import, call).</summary>
public sealed record CodeModulesRequest(string Root, int? Depth = null, string? Path = null, IReadOnlyList<string>? Kinds = null)
    : CodeRootRequest(Root);

// ---- answers ----------------------------------------------------------------------------------

/// <summary>
/// What every <c>code.*</c> answer carries. <see cref="Available"/> false means the request was
/// fine and there is nothing to answer it with here — <see cref="Reason"/> (one of
/// <see cref="CodeIntelReasons"/>) says why and <see cref="Hint"/> what to do. <see cref="Root"/> is
/// the root as the daemon resolved it; every path in the answer is relative to it, '/'-separated.
/// </summary>
public abstract record CodeIntelAnswer
{
    [JsonPropertyName("available")] public bool Available { get; init; } = true;
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("hint")] public string? Hint { get; init; }
    /// <summary>The provider that answered (or declined), by id.</summary>
    [JsonPropertyName("provider")] public string? Provider { get; init; }
    [JsonPropertyName("root")] public string? Root { get; init; }
}

/// <summary>A not-applicable answer to any <c>code.*</c> method: only the <see cref="CodeIntelAnswer"/> fields.</summary>
public sealed record CodeIntelUnavailableAnswer : CodeIntelAnswer
{
    public static CodeIntelUnavailableAnswer Of(string reason, string hint, string? root = null, string? provider = null)
        => new() { Available = false, Reason = reason, Hint = hint, Root = root, Provider = provider };
}

public sealed record CodeIndexProgress(
    [property: JsonPropertyName("phase")] string Phase,
    [property: JsonPropertyName("percent")] double Percent,
    [property: JsonPropertyName("filesScanned")] long FilesScanned,
    [property: JsonPropertyName("filesTotal")] long FilesTotal);

/// <summary>
/// <c>code.status</c>: which provider serves the root, whether its index is ready, and every
/// configured provider's verdict for this root (<see cref="Providers"/>, in selection order).
/// </summary>
public sealed record CodeStatusResponse : CodeIntelAnswer
{
    [JsonPropertyName("providerDisplayName")] public string? ProviderDisplayName { get; init; }
    [JsonPropertyName("providerVersion")] public string? ProviderVersion { get; init; }
    [JsonPropertyName("apiVersion")] public int? ApiVersion { get; init; }
    [JsonPropertyName("ready")] public bool Ready { get; init; }
    [JsonPropertyName("files")] public long Files { get; init; }
    [JsonPropertyName("symbols")] public long Symbols { get; init; }
    [JsonPropertyName("indexing")] public CodeIndexProgress? Indexing { get; init; }
    [JsonPropertyName("operations")] public IReadOnlyList<string> Operations { get; init; } = [];
    [JsonPropertyName("searchModes")] public IReadOnlyList<string> SearchModes { get; init; } = [];
    [JsonPropertyName("providers")] public IReadOnlyList<CodeIntelProviderDescriptor> Providers { get; init; } = [];
}

public sealed record CodeSearchContext(
    [property: JsonPropertyName("blockName")] string? BlockName,
    [property: JsonPropertyName("blockType")] string? BlockType,
    [property: JsonPropertyName("startLine")] int StartLine,
    [property: JsonPropertyName("endLine")] int EndLine,
    [property: JsonPropertyName("lines")] IReadOnlyList<string> Lines);

public sealed record CodeSearchHit(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("line")] int Line,
    [property: JsonPropertyName("column")] int Column,
    [property: JsonPropertyName("match")] string Match,
    [property: JsonPropertyName("score")] double? Score = null,
    [property: JsonPropertyName("context")] CodeSearchContext? Context = null);

public sealed record CodeSearchResponse : CodeIntelAnswer
{
    [JsonPropertyName("mode")] public string Mode { get; init; } = CodeSearchModes.Literal;
    [JsonPropertyName("hits")] public IReadOnlyList<CodeSearchHit> Hits { get; init; } = [];
    /// <summary>True when the provider had more hits than <c>max</c>.</summary>
    [JsonPropertyName("truncated")] public bool Truncated { get; init; }
}

/// <summary>One symbol. <see cref="Kind"/> is the provider's lower-case kind word (function, class, method, …).</summary>
public sealed record CodeSymbol(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("line")] int Line,
    [property: JsonPropertyName("endLine")] int? EndLine = null,
    [property: JsonPropertyName("container")] string? Container = null,
    [property: JsonPropertyName("signature")] string? Signature = null,
    [property: JsonPropertyName("exported")] bool? Exported = null,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("incomingRefs")] int? IncomingRefs = null,
    [property: JsonPropertyName("outgoingRefs")] int? OutgoingRefs = null,
    [property: JsonPropertyName("complexity")] int? Complexity = null);

public sealed record CodeSymbolsResponse : CodeIntelAnswer
{
    [JsonPropertyName("symbols")] public IReadOnlyList<CodeSymbol> Symbols { get; init; } = [];
    [JsonPropertyName("total")] public int Total { get; init; }
    [JsonPropertyName("truncated")] public bool Truncated { get; init; }
}

public sealed record CodeOutlineResponse : CodeIntelAnswer
{
    [JsonPropertyName("path")] public string Path { get; init; } = "";
    [JsonPropertyName("language")] public string? Language { get; init; }
    [JsonPropertyName("symbols")] public IReadOnlyList<CodeSymbol> Symbols { get; init; } = [];
}

public sealed record CodeDefinitionResponse : CodeIntelAnswer
{
    [JsonPropertyName("symbol")] public string Symbol { get; init; } = "";
    [JsonPropertyName("definitions")] public IReadOnlyList<CodeSymbol> Definitions { get; init; } = [];
}

public sealed record CodeReference(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("line")] int Line,
    [property: JsonPropertyName("column")] int Column,
    [property: JsonPropertyName("context")] string? Context = null);

public sealed record CodeReferencesResponse : CodeIntelAnswer
{
    [JsonPropertyName("symbol")] public string Symbol { get; init; } = "";
    [JsonPropertyName("references")] public IReadOnlyList<CodeReference> References { get; init; } = [];
    [JsonPropertyName("truncated")] public bool Truncated { get; init; }
}

public sealed record CodeLanguageStat(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("files")] long Files,
    [property: JsonPropertyName("loc")] long Loc);

public sealed record CodeEntryPoint(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("line")] int Line,
    // "api" | "main" | … — what made it an entry point, when the provider says.
    [property: JsonPropertyName("kind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind = null);

public sealed record CodeModuleSummary(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("files")] long Files,
    [property: JsonPropertyName("symbols")] long Symbols,
    [property: JsonPropertyName("loc")] long Loc,
    [property: JsonPropertyName("summary")] string? Summary = null,
    [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonPropertyName("language"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Language = null);

/// <summary><c>code.summary</c>: an orientation of the root (or the subtree <see cref="Path"/>).</summary>
public sealed record CodeSummaryResponse : CodeIntelAnswer
{
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("files")] public long Files { get; init; }
    /// <summary>Modules before the <c>maxModules</c> cap; <see cref="Modules"/> may hold fewer.</summary>
    [JsonPropertyName("moduleCount")] public int ModuleCount { get; init; }
    /// <summary>How the entry points were found: <c>annotated</c>, <c>framework</c> or <c>heuristic</c>, when the provider says.</summary>
    [JsonPropertyName("entryPointConfidence"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EntryPointConfidence { get; init; }
    [JsonPropertyName("symbols")] public long Symbols { get; init; }
    [JsonPropertyName("loc")] public long Loc { get; init; }
    [JsonPropertyName("languages")] public IReadOnlyList<CodeLanguageStat> Languages { get; init; } = [];
    [JsonPropertyName("entryPoints")] public IReadOnlyList<CodeEntryPoint> EntryPoints { get; init; } = [];
    [JsonPropertyName("modules")] public IReadOnlyList<CodeModuleSummary> Modules { get; init; } = [];
    /// <summary>A prose orientation, when the provider writes one.</summary>
    [JsonPropertyName("text")] public string? Text { get; init; }
}

public sealed record CodeModuleNode(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("language")] string? Language,
    [property: JsonPropertyName("files")] long Files,
    [property: JsonPropertyName("symbols")] long Symbols,
    [property: JsonPropertyName("loc")] long Loc);

/// <summary>A dependency between two <see cref="CodeModuleNode"/>s; <see cref="Kind"/> is <c>import</c> or <c>call</c>.</summary>
public sealed record CodeModuleEdge(
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("weight")] double Weight);

public sealed record CodeModulesResponse : CodeIntelAnswer
{
    [JsonPropertyName("nodes")] public IReadOnlyList<CodeModuleNode> Nodes { get; init; } = [];
    [JsonPropertyName("edges")] public IReadOnlyList<CodeModuleEdge> Edges { get; init; } = [];
}
