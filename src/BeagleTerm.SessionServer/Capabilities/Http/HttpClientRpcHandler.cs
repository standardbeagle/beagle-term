using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.Http;

/// <summary>
/// <c>http.*</c>: the HTTP client panel's host side. Sends from this host, keeps this host's history,
/// collections and environments, and owns the curl/wget import and the curl format — bctl, the
/// GUI and the frontend pass argv or a definition and render; they decide nothing. A curl or wget the
/// user TYPES never comes here: it runs the real program (<c>TypedCurlRunsTheRealProgramTests</c>).
///
/// <para>
/// Every input is bounded before it is used: the request params arrive inside a frame the transport
/// already bounds, and each DTO is checked (<see cref="Validate"/>) before it is sent or saved.
/// Errors are allowlisted messages; an unexpected fault goes through <c>RpcErrorScrub</c>.
/// </para>
/// </summary>
internal sealed class HttpClientRpcHandler : CapabilityHandler, IDisposable
{
    /// <summary>A single request definition, serialized, may be at most this long.</summary>
    internal const int MaxRequestChars = 1024 * 1024;
    internal const int MaxRows = 500;

    private readonly HttpClientStore _store;

    public override string CapabilityId => CapabilityIds.Http;

    public HttpRequestRunner Runner { get; }

    /// <summary>
    /// Opens a panel in the window beside a caller (<see cref="WindowCallRpcHandler.CallForAsync"/>):
    /// domain, cmd, args, the caller's PROVEN process id. Null in a daemon built without windows.
    /// </summary>
    internal Func<string, string, object, string?, CancellationToken, Task<WindowRequests.Answer>>? OpenInWindow { get; set; }

    internal const int MaxArgs = 1000;

    public HttpClientRpcHandler(HttpClientStore store, HttpRequestRunner runner)
    {
        _store = store;
        Runner = runner;
        Register(HttpCapabilityMethods.Send, RpcWork.Plumbing, HandleSend);
        Register(HttpCapabilityMethods.History, RpcWork.Plumbing, HandleHistory);
        Register(HttpCapabilityMethods.Parse, RpcWork.Plumbing, HandleParse);
        Register(HttpCapabilityMethods.Format, RpcWork.Plumbing, HandleFormat);
        Register(HttpCapabilityMethods.Request, RpcWork.Plumbing, HandleRequest);
        Register(HttpCapabilityMethods.CollectionsList, RpcWork.Plumbing, (c, r, ct) => c.ReplyAsync(r, Listed(_store.ListCollections()), ct));
        Register(HttpCapabilityMethods.EnvironmentsList, RpcWork.Plumbing, HandleEnvironments);
        Register(HttpCapabilityMethods.CollectionsSave, RpcWork.Plumbing, (c, r, ct) => SaveAsync<HttpCollection>(c, r, "collection", _store.SaveCollection, ct));
        Register(HttpCapabilityMethods.CollectionsSaveRequest, RpcWork.Plumbing, SaveRequestAsync);
        Register(HttpCapabilityMethods.EnvironmentsSave, RpcWork.Plumbing, (c, r, ct) => SaveAsync<HttpEnvironment>(c, r, "environment", _store.SaveEnvironment, ct));
        Register(HttpCapabilityMethods.CollectionsDelete, RpcWork.Plumbing, (c, r, ct) => DeleteAsync(c, r, _store.DeleteCollection, ct));
        Register(HttpCapabilityMethods.EnvironmentsDelete, RpcWork.Plumbing, (c, r, ct) => DeleteAsync(c, r, _store.DeleteEnvironment, ct));
    }

    public void Dispose() => Runner.Dispose();

    private static object Listed<T>(HttpStoreList<T> list) => new { items = list.Items, problem = list.Problem };

    /// <summary>Reads a DTO param, bounded by its raw length first. Null with an error when it is not one.</summary>
    internal static T? Read<T>(JsonRpcRequest request, string name, out string? error) where T : class
    {
        error = null;
        if (request.GetParam(name) is not { ValueKind: JsonValueKind.Object } el)
        {
            error = $"'{name}' is required";
            return null;
        }
        if (el.GetRawText().Length > MaxRequestChars)
        {
            error = $"'{name}' is too large";
            return null;
        }
        try
        {
            return el.Deserialize<T>(HttpRequestRunner.Json) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            error = $"'{name}' is not well formed";
            return null;
        }
    }

    /// <summary>Shape checks for a request definition. Null when it is fine.</summary>
    internal static string? Validate(HttpRequestSpec r)
    {
        if (string.IsNullOrWhiteSpace(r.Url)) return "A URL is required";
        if (r.Query is null || r.Headers is null || r.Body is null || r.Auth is null || r.Body.Fields is null) return "The request is not well formed";
        if (r.Query.Count > MaxRows || r.Headers.Count > MaxRows || r.Body.Fields.Count > MaxRows) return $"At most {MaxRows} rows per table";
        if (!HttpBodyModes.IsKnown(r.Body.Mode)) return "Unknown body mode";
        if (!HttpAuthTypes.IsKnown(r.Auth.Type)) return "Unknown auth type";
        if (r.Auth.KeyIn is not (null or "header" or "query")) return "API key goes in a header or the query";
        if (r.TimeoutSeconds is { } t && (t <= 0 || t > 86400)) return "Timeout must be between 0 and 86400 seconds";
        return null;
    }

    private async Task HandleSend(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var spec = Read<HttpRequestSpec>(request, "request", out var error);
        error ??= spec is null ? "'request' is required" : Validate(spec);
        if (error is not null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, error, ct);
            return;
        }

        HttpEnvironment? environment = null;
        if (request.GetStringParam("environment") is { Length: > 0 } envName)
        {
            environment = _store.FindEnvironment(envName);
            if (environment is null)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such environment on this host", ct);
                return;
            }
        }

        try
        {
            var result = await Runner.SendAsync(spec!, environment, ct);
            await client.ReplyAsync(request, new { request = result.Request, response = result.Response }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, HttpCapabilityMethods.Send, ex, ct);
        }
    }

    /// <summary>
    /// <c>http.request {args?: string[], request?: {...}, send?, open?, environment?, desktop?, callerToken?}</c>
    /// — <c>bctl http</c> and the MCP <c>http_request</c> tool. <c>args</c> is argv exactly as the
    /// caller's shell split it (<see cref="HttpCommandLine.ParseArgs"/>: <c>curl …</c>, <c>wget …</c>, or
    /// curl's arguments alone); <c>request</c> is a definition instead. With <c>send</c> it is sent from
    /// this host and the reply carries <c>response</c> and curl's <c>exitCode</c>. With <c>open</c>
    /// (default: when not sending) the window opens it as an HTTP panel beside the calling terminal —
    /// proved by its token, never a claimed id — showing the response when one was sent. Nothing is
    /// sent unless asked.
    /// </summary>
    private async Task HandleRequest(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        HttpRequestSpec? spec;
        string? error = null;
        if (request.GetParam("args") is { ValueKind: JsonValueKind.Array } argv)
        {
            if (argv.GetArrayLength() > MaxArgs || argv.GetRawText().Length > MaxRequestChars)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Too many arguments", ct);
                return;
            }
            var words = new List<string>();
            foreach (var a in argv.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.String)
                {
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "'args' must be strings", ct);
                    return;
                }
                words.Add(a.GetString()!);
            }
            var decision = HttpCommandLine.ParseArgs(words);
            spec = decision.Request;
            if (spec is null) error = $"Cannot import that request: {decision.NativeReason}";
        }
        else
        {
            spec = Read<HttpRequestSpec>(request, "request", out error);
            if (error == "'request' is required") error = "Give 'args' (curl or wget arguments) or 'request'";
        }
        error ??= Validate(spec!);
        if (error is not null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, error, ct);
            return;
        }

        var send = request.GetParam("send") is { ValueKind: JsonValueKind.True };
        var open = request.GetParam("open") is { ValueKind: JsonValueKind.True or JsonValueKind.False } o
            ? o.ValueKind == JsonValueKind.True
            : !send;

        HttpExchangeResult? exchange = null;
        if (send)
        {
            HttpEnvironment? environment = null;
            if (request.GetStringParam("environment") is { Length: > 0 } envName
                && (environment = _store.FindEnvironment(envName)) is null)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such environment on this host", ct);
                return;
            }
            try
            {
                exchange = await Runner.SendAsync(spec!, environment, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, HttpCapabilityMethods.Request, ex, ct);
                return;
            }
        }

        object? panel = null;
        if (open)
        {
            var callerProcessId = CallerIdentity.Of(client, request).ProcessId;
            var desktop = request.GetStringParam("desktop");
            var args = new Dictionary<string, object?> { ["request"] = exchange?.Request ?? spec };
            if (exchange is not null) args["response"] = exchange.Response;
            if (!string.IsNullOrEmpty(desktop) && desktop.Length <= 256) args["desktop"] = desktop;
            var answer = OpenInWindow is { } openInWindow
                ? await openInWindow("panel", "http", args, callerProcessId, ct)
                : new WindowRequests.Answer(false, null, "no-window");
            if (!answer.Ok)
            {
                var reason = WindowCallContract.ReasonOrFailed(answer.Reason);
                var detail = WindowCallContract.ScrubDetail(reason, answer.Detail);
                if (exchange is null)
                {
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, WindowCallContract.Reasons[reason],
                        detail is null ? new { reason } : new { reason, detail }, ct);
                    return;
                }
                // Sent already: the answer is the response; the panel's failure rides along.
                panel = new { opened = false, reason, message = WindowCallContract.Reasons[reason] };
            }
            else
            {
                panel = answer.Result;
            }
        }

        await client.ReplyAsync(request, new
        {
            request = exchange?.Request ?? spec,
            response = exchange?.Response,
            exitCode = exchange?.ExitCode,
            panel,
        }, ct);
    }

    /// <summary>
    /// <c>http.history {limit?}</c>, or <c>{id, includeCredentials?}</c> for one entry with its request.
    /// What was typed is for the user's window: a terminal (<see cref="CallerIdentity.IsTerminal"/>, the caller
    /// rule of <c>secret.credential</c>) gets names only, whatever it asks (<see cref="HttpCredentials.NamesOnly"/>).
    /// </summary>
    private async Task HandleHistory(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var terminal = CallerIdentity.IsTerminal(client, request);
        if (request.GetParam("id") is { ValueKind: JsonValueKind.Number } idEl && idEl.TryGetInt32(out var id))
        {
            var include = request.GetParam("includeCredentials") is { ValueKind: JsonValueKind.True };
            var entry = Runner.HistoryEntry(id, include, terminal);
            if (entry is null)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such history entry", ct);
                return;
            }
            await client.ReplyAsync(request, new { entry }, ct);
            return;
        }
        var limit = request.GetParam("limit") is { ValueKind: JsonValueKind.Number } l && l.TryGetInt32(out var n) ? n : 50;
        await client.ReplyAsync(request, new { entries = Runner.History(limit, terminal) }, ct);
    }

    /// <summary>
    /// <c>http.environments.list</c>, with the caller rule of <see cref="HandleHistory"/>: a terminal gets names
    /// and references, the window every value but a typed credential. What is withheld is blank and marked, and
    /// keeps its saved value when it is saved back so.
    /// </summary>
    private Task HandleEnvironments(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var list = _store.ListEnvironments();
        Func<HttpEnvironment, HttpEnvironment> shown =
            CallerIdentity.IsTerminal(client, request) ? HttpCredentials.NamesOnly : HttpCredentials.ForPersistence;
        return client.ReplyAsync(request, Listed(list with { Items = list.Items.Where(e => e is not null).Select(shown).ToList() }), ct);
    }

    private static async Task HandleParse(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var line = request.GetStringParam("commandLine");
        if (string.IsNullOrWhiteSpace(line))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "'commandLine' is required", ct);
            return;
        }
        var decision = HttpCommandLine.Parse(line);
        await client.ReplyAsync(request, new { widget = decision.IsWidget, request = decision.Request, reason = decision.NativeReason }, ct);
    }

    private static async Task HandleFormat(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var spec = Read<HttpRequestSpec>(request, "request", out var error);
        error ??= spec is null ? "'request' is required" : Validate(spec);
        if (error is not null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, error, ct);
            return;
        }
        var include = request.GetParam("includeCredentials") is { ValueKind: JsonValueKind.True };
        await client.ReplyAsync(request, new { commandLine = CurlFormatter.Format(spec!, include) }, ct);
    }

    private static async Task SaveAsync<T>(ServerClient client, JsonRpcRequest request, string name,
        Func<T, HttpStoreOutcome> save, CancellationToken ct) where T : class
    {
        var item = Read<T>(request, name, out var error);
        if (item is HttpCollection c)
        {
            foreach (var i in c.Items)
            {
                var bad = i.Request is null ? "no request" : Validate(i.Request);
                if (bad is not null) { error = $"'{i.Name}': {bad}"; break; }
            }
        }
        if (error is not null || item is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, error ?? $"'{name}' is required", ct);
            return;
        }
        await ReplySavedAsync(client, request, save(item), ct);
    }

    /// <summary><c>http.collections.saveRequest</c> <c>{collection, item}</c>.</summary>
    private async Task SaveRequestAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var item = Read<HttpCollectionItem>(request, "item", out var error);
        if (item is not null) error = item.Request is null ? "'item' has no request" : Validate(item.Request);
        var collection = request.GetParam("collection") is { ValueKind: JsonValueKind.String } c ? c.GetString() : null;
        if (error is null && collection is null) error = "'collection' is required";
        if (error is not null || item is null || collection is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, error ?? "'item' is required", ct);
            return;
        }
        await ReplySavedAsync(client, request, _store.SaveRequest(collection, item), ct);
    }

    private static async Task ReplySavedAsync(ServerClient client, JsonRpcRequest request, HttpStoreOutcome outcome, CancellationToken ct)
    {
        if (outcome.Error is not null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, outcome.Error, ct);
            return;
        }
        await client.ReplyAsync(request, new { saved = true, preserved = outcome.Preserved, redacted = outcome.Redacted }, ct);
    }

    private static async Task DeleteAsync(ServerClient client, JsonRpcRequest request, Func<string, HttpStoreOutcome> delete, CancellationToken ct)
    {
        var name = request.GetStringParam("name");
        if (string.IsNullOrEmpty(name))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "'name' is required", ct);
            return;
        }
        var outcome = delete(name);
        if (outcome.Error is not null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, outcome.Error, ct);
            return;
        }
        await client.ReplyAsync(request, new { deleted = true }, ct);
    }
}
