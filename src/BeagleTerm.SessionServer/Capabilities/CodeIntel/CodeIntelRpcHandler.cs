using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;
using M = BeagleTerm.Capabilities.CodeIntelCapabilityMethods;

namespace BeagleTerm.SessionServer.Capabilities.CodeIntel;

/// <summary>
/// The <c>code.*</c> methods: validates a request (root resolved and every path held to it,
/// bounds checked before anything is asked), hands it to <see cref="CodeIntelRegistry"/>, and
/// answers in the capability's own shapes.
///
/// <para>
/// Three kinds of answer, kept apart on purpose: a caller's mistake is InvalidParams with a fixed
/// message; "nothing here can answer that" is a SUCCESSFUL <c>{available:false, reason, hint}</c>;
/// a provider that was reached and failed is <see cref="CodeIntelErrors.ProviderFailed"/> with an
/// allowlisted message. Anything else is <see cref="RpcErrorScrub"/>'s opaque internal error.
/// </para>
/// <para>
/// Stateless per client: every method is unordered (<see cref="DispatchOrdering"/>), and
/// <c>code.search</c> is cancellable, so a search the user has typed past stops instead of
/// finishing for nobody. Per-root state (which index server serves a root) belongs to the provider
/// and is shared by every client of this daemon, which is what one index per root means.
/// </para>
/// </summary>
internal sealed class CodeIntelRpcHandler : CapabilityHandler
{
    internal const int DefaultMax = 100;
    internal const int MaxResults = 1000;
    internal const int MaxQueryChars = 1024;
    internal const int MaxSymbolChars = 512;
    internal const int MaxScopePaths = 64;
    internal const int MaxDepth = 16;
    internal const int MaxModules = 500;
    internal const string MalformedRequest = "Malformed code-intelligence request";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly IReadOnlySet<string> EdgeKinds = new HashSet<string>(StringComparer.Ordinal) { "import", "call" };

    private readonly CodeIntelRegistry _registry;

    public CodeIntelRpcHandler(CodeIntelRegistry registry)
    {
        _registry = registry;
        foreach (var method in M.All) Register(method, RpcWork.Plumbing, Handle);
    }

    public override string CapabilityId => CapabilityIds.CodeIntel;

    /// <summary>Every configured provider and what it implements; per-root verdicts come from <c>code.status</c>.</summary>
    public override CapabilityDetails? Details => new(Providers: _registry.Providers
        .Select(p => new CodeIntelProviderDescriptor(p.Id, p.DisplayName, p.Operations, p.SearchModes))
        .ToList());

    public override Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
        => _registry.AnyAvailableAsync(cancellationToken);

    private async Task Handle(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        try
        {
            var answer = await AnswerAsync(request.Method, request.Params, ct).ConfigureAwait(false);
            await client.WriteResponseAsync(request.Id, answer, ct).ConfigureAwait(false);
        }
        catch (CodeIntelRequestException ex)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, ex.Message, ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, MalformedRequest, ct).ConfigureAwait(false);
        }
        catch (CodeIntelProviderException ex)
        {
            if (ex.InnerException is { } inner) RpcErrorScrub.LogFault(request.Method, inner);
            await client.WriteErrorAsync(request.Id, CodeIntelErrors.ProviderFailed, ex.Message, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, request.Method, ex, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The answer object for one request. Test seam: no wire involved.</summary>
    internal async Task<CodeIntelAnswer> AnswerAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        switch (method)
        {
            case M.Status:
            {
                var p = Parse<CodeStatusRequest>(parameters);
                var root = CodeRoot.Resolve(p.Root);
                return await _registry.StatusAsync(root, p.Start ?? true, ct).ConfigureAwait(false);
            }
            case M.Search:
            {
                var p = Parse<CodeSearchRequest>(parameters);
                var root = CodeRoot.Resolve(p.Root);
                var query = Required(p.Query, "query", MaxQueryChars);
                var mode = p.Mode is null or "" ? CodeSearchModes.Literal : p.Mode;
                if (!CodeSearchModes.All.Contains(mode))
                    throw new CodeIntelRequestException("'mode' must be literal, regex or semantic");
                if (p.Paths is { Count: > MaxScopePaths })
                    throw new CodeIntelRequestException($"At most {MaxScopePaths} 'paths' may scope a search");
                var paths = (p.Paths ?? Array.Empty<string>())
                    .Select(path => root.Contain(path, "paths"))
                    .Where(path => !string.IsNullOrEmpty(path))
                    .Select(path => path!)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var q = new CodeSearchQuery(query, mode, paths, Bound(p.Max), p.IgnoreCase ?? false);
                return await _registry.RunAsync(root, CodeIntelOperations.Search, mode,
                    provider => provider.SearchAsync(root, q, ct), ct).ConfigureAwait(false);
            }
            case M.Symbols:
            {
                var p = Parse<CodeSymbolsRequest>(parameters);
                var root = CodeRoot.Resolve(p.Root);
                var q = new CodeSymbolsQuery(Optional(p.Query, "query", MaxSymbolChars), Kind(p.Kind), Bound(p.Max));
                return await _registry.RunAsync(root, CodeIntelOperations.Symbols, null,
                    provider => provider.SymbolsAsync(root, q, ct), ct).ConfigureAwait(false);
            }
            case M.Outline:
            {
                var p = Parse<CodeOutlineRequest>(parameters);
                var root = CodeRoot.Resolve(p.Root);
                var path = root.Contain(p.Path, "path");
                if (string.IsNullOrEmpty(path)) throw new CodeIntelRequestException("'path' must name a file inside the project root");
                return await _registry.RunAsync(root, CodeIntelOperations.Outline, null,
                    provider => provider.OutlineAsync(root, path, ct), ct).ConfigureAwait(false);
            }
            case M.Definition:
            case M.References:
            {
                var p = Parse<CodeSymbolRequest>(parameters);
                var root = CodeRoot.Resolve(p.Root);
                var symbol = Required(p.Symbol, "symbol", MaxSymbolChars);
                var max = Bound(p.Max);
                return method == M.Definition
                    ? await _registry.RunAsync(root, CodeIntelOperations.Definition, null,
                        provider => provider.DefinitionAsync(root, symbol, max, ct), ct).ConfigureAwait(false)
                    : await _registry.RunAsync(root, CodeIntelOperations.References, null,
                        provider => provider.ReferencesAsync(root, symbol, max, ct), ct).ConfigureAwait(false);
            }
            case M.Summary:
            {
                var p = Parse<CodeSummaryRequest>(parameters);
                var root = CodeRoot.Resolve(p.Root);
                var path = root.Contain(p.Path, "path");
                if (p.Depth is { } sd && (sd < 1 || sd > MaxDepth))
                    throw new CodeIntelRequestException($"'depth' must be between 1 and {MaxDepth}");
                if (p.MaxModules is { } mm && (mm < 1 || mm > MaxModules))
                    throw new CodeIntelRequestException($"'maxModules' must be between 1 and {MaxModules}");
                var q = new CodeSummaryQuery(string.IsNullOrEmpty(path) ? null : path, p.Depth, p.MaxModules);
                return await _registry.RunAsync(root, CodeIntelOperations.Summary, null,
                    provider => provider.SummaryAsync(root, q, ct), ct).ConfigureAwait(false);
            }
            case M.Modules:
            {
                var p = Parse<CodeModulesRequest>(parameters);
                var root = CodeRoot.Resolve(p.Root);
                var path = root.Contain(p.Path, "path");
                if (p.Depth is { } d && (d < 1 || d > MaxDepth))
                    throw new CodeIntelRequestException($"'depth' must be between 1 and {MaxDepth}");
                var kinds = (p.Kinds ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToList();
                if (kinds.Any(k => !EdgeKinds.Contains(k)))
                    throw new CodeIntelRequestException("'kinds' may name only import and call");
                var q = new CodeModulesQuery(p.Depth, string.IsNullOrEmpty(path) ? null : path, kinds);
                return await _registry.RunAsync(root, CodeIntelOperations.Modules, null,
                    provider => provider.ModulesAsync(root, q, ct), ct).ConfigureAwait(false);
            }
            default:
                throw new CodeIntelRequestException(MalformedRequest);
        }
    }

    private static T Parse<T>(JsonElement? parameters) where T : CodeRootRequest
    {
        if (parameters is not { ValueKind: JsonValueKind.Object } obj)
            throw new CodeIntelRequestException(CodeRoot.RootRequired);
        return obj.Deserialize<T>(JsonOptions) ?? throw new CodeIntelRequestException(MalformedRequest);
    }

    /// <summary>A result count: absent or non-positive is the default, anything above the cap is the cap.</summary>
    internal static int Bound(int? max) => max is null or <= 0 ? DefaultMax : Math.Min(max.Value, MaxResults);

    private static string Required(string? value, string name, int maxChars)
        => Optional(value, name, maxChars) ?? throw new CodeIntelRequestException($"'{name}' is required");

    private static string? Optional(string? value, string name, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Length > maxChars) throw new CodeIntelRequestException($"'{name}' is longer than {maxChars} characters");
        if (value.Contains('\0')) throw new CodeIntelRequestException($"'{name}' must not contain NUL");
        return value;
    }

    /// <summary>A symbol kind is a word or a comma list of words: the provider decides which it knows.</summary>
    private static string? Kind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) return null;
        if (kind.Length > 128 || !kind.All(c => char.IsAsciiLetter(c) || c is ',' or '_' or '-'))
            throw new CodeIntelRequestException("'kind' must be a symbol kind word, or a comma list of them");
        return kind.ToLowerInvariant();
    }
}
