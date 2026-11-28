using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell;
using M = BeagleTerm.Capabilities.CodeIntelCapabilityMethods;

namespace BeagleTerm.SessionServer.Capabilities.CodeIntel;

/// <summary>
/// The PowerShell face of code intelligence (<c>Find-Code</c>, <c>Get-CodeSummary</c> in
/// <c>CodeIntelFunctions.ps1</c>). It goes through the very handler <c>code.*</c> does — same root
/// resolution, same containment, same bounds, same registry and therefore the same index server
/// per root — so a function and the RPC cannot answer one question two ways.
///
/// <para>
/// Lives in the SessionServer rather than BeagleTerm.Services with the other PowerShell services:
/// the provider layer is here, and Services referencing Capabilities would only exist to carry it.
/// Registered per host by <see cref="Registration"/>, from <c>SessionManagerInstance.CreateHost</c>.
/// </para>
/// </summary>
public sealed class CodeIntelPowerShellService
{
    public const string VariableName = "__BeagleCodeIntelService";
    public const string ScriptFile = "CodeIntelFunctions.ps1";

    private readonly CodeIntelRpcHandler _handler;

    public CodeIntelPowerShellService() : this(CodeIntelRegistry.ForHost) { }

    public CodeIntelPowerShellService(CodeIntelRegistry registry) => _handler = new CodeIntelRpcHandler(registry);

    /// <summary>The registration a PowerShell host injects; one shared service, it holds no per-session state.</summary>
    internal static ServiceRegistration Registration { get; } =
        new(VariableName, new CodeIntelPowerShellService(), ScriptFile, "code");

    public Task<CodeIntelAnswer> SearchAsync(string root, string query, string? mode, string[]? paths, int max,
        bool ignoreCase, CancellationToken ct)
        => AskAsync(M.Search, new { root, query, mode, paths, max, ignoreCase }, ct);

    public Task<CodeIntelAnswer> SummaryAsync(string root, string? path, int? depth, CancellationToken ct)
        => AskAsync(M.Summary, new { root, path, depth }, ct);

    public Task<CodeIntelAnswer> StatusAsync(string root, CancellationToken ct)
        => AskAsync(M.Status, new { root, start = true }, ct);

    private Task<CodeIntelAnswer> AskAsync(string method, object parameters, CancellationToken ct)
        => _handler.AnswerAsync(method, JsonSerializer.SerializeToElement(parameters, JsonSerializerOptions.Web), ct);
}
