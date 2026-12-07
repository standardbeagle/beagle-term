using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Parameters as forms. The daemon reads the command (it is the one that has it) and decides the command line; the
/// form is a wrapper that shows the schema and sends values.
///
/// <list type="bullet">
/// <item><c>sm.form.read { sessionManagerId, command, positional?[] }</c> → <c>{ form }</c> (null for an unknown
/// command); or <c>{ line }</c> → <c>{ form, values, fromSelection }</c>, the first command of a typed line with the
/// values it gives (PowerShell's own static binding), so a form opens prefilled. <c>positional</c> are the values of filled positional parameters, for a command whose dynamic
/// parameters depend on them.</item>
/// <item><c>sm.form.build { sessionManagerId, command, set?, values{} }</c> → <c>{ commandLine, missing[], problems[],
/// usesSelection, ready }</c>. Pure (no runspace), from the form last read; runs nothing — the client runs the line
/// with <c>sm.exec</c>, so it is in history like anything typed.</item>
/// </list>
/// </summary>
internal sealed partial class SmRuntimeRpcHandler
{
    internal const int MaxFormValues = 128;

    private void RegisterForms()
    {
        Register("sm.form.read", RpcWork.Plumbing, HandleFormRead);
        Register("sm.form.build", RpcWork.Plumbing, HandleFormBuild);
        Register("sm.form.explain", RpcWork.Plumbing, HandleFormExplain);
    }

    /// <summary>
    /// <c>sm.form.explain { sessionManagerId, line }</c> → <c>{ stages[], errors[] }</c>: each stage's command, what it
    /// is, its synopsis, and every argument with the parameter it binds to and that parameter's help. Runs nothing.
    /// </summary>
    private Task HandleFormExplain(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            if (request.GetStringParam("line") is not { Length: > 0 and <= BeagleTerm.PowerShell.Assist.CommandExplainer.MaxLineChars } line)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "'line' must be a command line", ct);
                return;
            }
            var explanation = sm.ExplainLine(line, ct);
            await client.WriteResponseAsync(request.Id, new { stages = explanation.Stages, errors = explanation.Errors }, ct);
        });

    private static string? CommandParam(JsonRpcRequest request) =>
        request.GetStringParam("command") is { Length: > 0 and <= 512 } c && !c.Contains('\n') ? c.Trim() : null;

    private Task HandleFormRead(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            if (request.GetStringParam("line") is { Length: > 0 } line)
            {
                if (line.Length > 16 * 1024)
                {
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "'line' is too long", ct);
                    return;
                }
                var (lineForm, values, fromSelection) = sm.ReadCommandFormForLine(line, ct);
                await client.WriteResponseAsync(request.Id, new { form = lineForm, values, fromSelection }, ct);
                return;
            }
            if (CommandParam(request) is not { } command)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "'command' (or 'line') must name one command", ct);
                return;
            }
            List<string>? positional = null;
            if (request.GetParam("positional") is { ValueKind: JsonValueKind.Array } arr)
            {
                positional = arr.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String && e.GetString()!.Length <= 4096)
                    .Select(e => e.GetString()!).Take(BeagleTerm.PowerShell.Forms.CommandFormReader.MaxArguments).ToList();
            }
            var form = sm.ReadCommandForm(command, positional, ct);
            await client.WriteResponseAsync(request.Id, new { form }, ct);
        });

    private Task HandleFormBuild(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        WithManager(client, request, ct, async sm =>
        {
            if (CommandParam(request) is not { } command)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "'command' must name one command", ct);
                return;
            }
            var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            if (request.GetParam("values") is { ValueKind: JsonValueKind.Object } obj)
            {
                foreach (var prop in obj.EnumerateObject())
                {
                    if (values.Count >= MaxFormValues) break;
                    values[prop.Name] = prop.Value.Clone();
                }
            }
            var built = sm.BuildCommandLine(command, request.GetStringParam("set"), values);
            if (built is null)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Read the form first (sm.form.read)", ct);
                return;
            }
            await client.WriteResponseAsync(request.Id, new
            {
                commandLine = built.CommandLine,
                missing = built.Missing,
                problems = built.Problems,
                usesSelection = built.UsesSelection,
                ready = built.Ready,
            }, ct);
        });
}
