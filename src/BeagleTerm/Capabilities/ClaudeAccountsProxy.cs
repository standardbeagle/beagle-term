using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>A host refused, or answered with something else; the message is one it may show.</summary>
internal sealed class ClaudeAccountsException(string message) : Exception(message);

/// <summary>GUI-side thin forwarder for the Claude accounts capability (docs/features/claude-accounts.md), always as the local window.</summary>
internal sealed class ClaudeAccountsProxy(ISessionBridge bridge)
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public Task<ClaudeAccountStateResponse> StateAsync(bool fresh, CancellationToken ct) => AskAsync<ClaudeAccountStateResponse>(ClaudeAccountMethods.State, new() { ["fresh"] = fresh }, ct);
    public Task<ClaudeUsageResponse> UsageAsync(CancellationToken ct) => AskAsync<ClaudeUsageResponse>(ClaudeAccountMethods.Usage, [], ct);
    public Task<ClaudeLoginResponse> LoginAsync(string dir, string email, CancellationToken ct) =>
        AskAsync<ClaudeLoginResponse>(ClaudeAccountMethods.Login, new() { ["dir"] = dir, ["email"] = email }, ct);
    public Task<ClaudeLoginResponse> ChatLoginAsync(string processId, CancellationToken ct) =>
        AskAsync<ClaudeLoginResponse>(ClaudeAccountMethods.Login, new() { ["processId"] = processId }, ct);
    public Task<ClaudeLoginResult> LoginWaitAsync(string loginId, CancellationToken ct) => AskAsync<ClaudeLoginResult>(ClaudeAccountMethods.LoginWait, new() { ["loginId"] = loginId }, ct);
    public Task<JsonElement> LoginCancelAsync(string loginId, CancellationToken ct) => AskAsync<JsonElement>(ClaudeAccountMethods.LoginCancel, new() { ["loginId"] = loginId }, ct);
    public Task<JsonElement> ResumeAsync(IReadOnlyList<string> processIds, CancellationToken ct) => AskAsync<JsonElement>(ClaudeAccountMethods.Resume, new() { ["processIds"] = processIds }, ct);
    public Task<JsonElement> AnnounceAsync(string? title, string? body, string? button, CancellationToken ct) =>
        AskAsync<JsonElement>(ClaudeAccountMethods.Announce, title is null ? [] : new() { ["title"] = title, ["body"] = body, ["button"] = button }, ct);

    private async Task<T> AskAsync<T>(string method, Dictionary<string, object?> args, CancellationToken ct)
    {
        var response = await bridge.SendRequestAsync(method, WindowDeclaration.Local.Into(args), ct).ConfigureAwait(false);
        if (response.IsError || response.Result is not { } result)
            throw new ClaudeAccountsException(response.Error?.Code switch
            {
                JsonRpcProtocol.MethodNotFound => "This host's session server is too old for this. Update it from its menu.",
                JsonRpcProtocol.InvalidParams when response.Error!.Data is JsonElement { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("reason", out var r)
                    && r.ValueKind == JsonValueKind.String && ClaudeAccountReasons.Words.TryGetValue(r.GetString()!, out var words) => words,
                _ => "The host could not answer",
            });
        try { return result.Deserialize<T>(Options) ?? throw new ClaudeAccountsException("The host returned a malformed answer"); }
        catch (JsonException) { throw new ClaudeAccountsException("The host returned a malformed answer"); }
    }
}
