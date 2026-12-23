using System.Text.Json;
using BeagleTerm.SessionServer.Templates;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Agent templates (<c>docs/guides/agent-templates.md</c>) on the spawn paths. The daemon of the host
/// that runs the agent owns the whole decision — which file, what argv, which cwd and environment —
/// so <c>bctl op start --template</c>, <c>term split --template</c>, the MCP tools and the window
/// pass a name and a task and nothing else.
///
/// <list type="bullet">
/// <item><c>template.list</c> → <c>{directory, templates:[…], problems:[{name, file, reason}]}</c>.</item>
/// <item><c>process.spawn {template, task?, title?}</c> and <c>pane.split {template, task?, title?}</c>
/// start the template's program in place of <c>command</c>/<c>argv</c> (giving both is refused).</item>
/// </list>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>Where templates come from; the daemon's own directory unless a test points it elsewhere.</summary>
    internal AgentTemplateStore Templates { get; set; } = AgentTemplateStore.ForHost();

    /// <summary>How long a role is shown in a listing; the full text stays in the file.</summary>
    internal const int ListedRoleChars = 500;

    private void RegisterTemplateMethods() => Register("template.list", RpcWork.Plumbing, HandleTemplateList);

    private async Task HandleTemplateList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        try
        {
            var listing = Templates.List();
            await client.ReplyAsync(request, new
            {
                directory = listing.Directory,
                templates = listing.Templates.Select(t => new
                {
                    name = t.Name,
                    description = t.Description,
                    command = t.Command,
                    role = t.Role is null ? null : t.Role.Length > ListedRoleChars ? t.Role[..ListedRoleChars] + "…" : t.Role,
                    roleChars = t.Role?.Length ?? 0,
                    cwd = t.Cwd,
                    // Names only: a value may be a token the user put there.
                    env = t.Env.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
                    namePrefix = t.NamePrefix,
                }),
                problems = listing.Problems.Select(p => new { name = p.Name, file = p.File, reason = p.Reason }),
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "template.list", ex, ct);
        }
    }

    /// <summary>A spawn's template, expanded; <see cref="TitleFor"/> names the terminal when the caller did not.</summary>
    internal sealed record TemplateSpawn(string Name, string TitlePrefix, ExpandedTemplate Expanded)
    {
        public string TitleFor(int paneNumber) => $"{TitlePrefix}-{paneNumber}";
        public string Tag => "template:" + Name;
    }

    /// <summary>
    /// Reads <c>template</c> / <c>task</c> from a spawn request. Not refused and null: no template was
    /// asked for. Refused: the error is already written (allowlisted text, request id echoed).
    /// </summary>
    private async Task<(bool Refused, TemplateSpawn? Spawn)> ResolveTemplateAsync(ServerClient client,
        JsonRpcRequest request, string commandParam, CancellationToken ct)
    {
        var templateEl = request.GetParam("template");
        if (templateEl is null || templateEl.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return (false, null);

        async Task<(bool, TemplateSpawn?)> Refuse(string message, object data)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, data, ct);
            return (true, null);
        }

        if (templateEl.Value.ValueKind != JsonValueKind.String || templateEl.Value.GetString() is not { Length: > 0 } name)
            return await Refuse("'template' must be a template name", new { reason = "bad-template" });
        if (request.GetParam(commandParam) is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } given
            && !(given.ValueKind == JsonValueKind.Array && given.GetArrayLength() == 0))
            return await Refuse($"Give a template or '{commandParam}', not both", new { reason = "template-and-command" });

        string? task = null;
        if (request.GetParam("task") is { } taskEl && taskEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (taskEl.ValueKind != JsonValueKind.String)
                return await Refuse("'task' must be a string", new { reason = "bad-task" });
            task = taskEl.GetString()!;
            if (task.Length > AgentTemplateLimits.MaxTaskChars || task.Contains('\0'))
                return await Refuse($"'task' must be at most {AgentTemplateLimits.MaxTaskChars} characters, without NUL",
                    new { reason = "bad-task" });
        }

        var shownName = AgentTemplateParser.IsValidName(name) ? name : null;
        switch (Templates.TryGet(name, out var template, out var problem))
        {
            case AgentTemplateStore.Lookup.NotFound:
                return await Refuse(shownName is null
                        ? "Not a template name (letters, digits, '.', '_', '-')"
                        : $"No template named '{shownName}' on this host (bctl templates lists them)",
                    new { reason = "template-not-found", template = shownName });
            case AgentTemplateStore.Lookup.Invalid:
                return await Refuse($"Template '{shownName}' cannot be used: {problem}",
                    new { reason = "template-invalid", template = shownName, problem });
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var expanded = AgentTemplateExpander.Expand(template!, task, home);
        // A request's own cwd wins and is validated by the caller; the template's is checked here.
        if (expanded.Cwd is not null && request.GetStringParam("cwd") is not { Length: > 0 }
            && (!Path.IsPathRooted(expanded.Cwd) || !Directory.Exists(expanded.Cwd)))
            return await Refuse($"Template '{shownName}' names a cwd that does not exist on this host",
                new { reason = "bad-cwd", template = shownName });

        ServerLog.Log($"template: {name} -> {CommandLog.Name(expanded.Command, expanded.Args)}, task {task?.Length ?? 0} chars");
        return (false, new TemplateSpawn(template!.Name, template.NamePrefix ?? template.Name, expanded));
    }

    /// <summary>The spawn's environment: the template's, then the request's (BEAGLE_* plumbing) over it.</summary>
    private static Dictionary<string, string>? MergeTemplateEnv(TemplateSpawn? spawn, Dictionary<string, string>? requestEnv)
    {
        if (spawn is null || spawn.Expanded.Env.Count == 0) return requestEnv;
        var merged = new Dictionary<string, string>(spawn.Expanded.Env, StringComparer.Ordinal);
        if (requestEnv is not null)
            foreach (var (k, v) in requestEnv) merged[k] = v;
        return merged;
    }

    /// <summary>The spawn's tags with <c>template:&lt;name&gt;</c> added, room permitting.</summary>
    private static List<string> WithTemplateTag(List<string> tags, TemplateSpawn? spawn)
    {
        if (spawn is not null && tags.Count < MaxTags && !tags.Contains(spawn.Tag)) tags.Add(spawn.Tag);
        return tags;
    }
}
