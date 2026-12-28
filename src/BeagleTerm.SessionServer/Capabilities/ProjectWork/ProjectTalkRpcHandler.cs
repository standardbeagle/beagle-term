using BeagleTerm.Acp;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// A talk with an AI about planning a project (<see cref="ProjectTalkCapabilityMethods"/>): the programs of this host that can hold
/// one, and what the window starts for one, with <see cref="ProjectBrief"/>. No permission question is weakened and no plan mode is
/// set: the plan modes of claude and agy end in "now do it", and refuse the commands that add a task.
/// </summary>
internal sealed class ProjectTalkRpcHandler : CapabilityHandler
{
    private const int MaxChoiceChars = 128;

    private readonly HostWork _host;

    public override string CapabilityId => CapabilityIds.ProjectTalk;

    internal Func<string, (ProjectEntry? Entry, IReadOnlyList<ProjectEntry> Ambiguous)> Find { get; init; } = _ => (null, []);
    /// <summary>Where a project's work starts on this host; null when it has no folder here.</summary>
    internal Func<ProjectEntry, string?> FolderOf { get; init; } = ProjectRegistry.RootOf;
    /// <summary>Whether a program is found on this host, as a start would look for it.</summary>
    internal Func<string, bool> Has { get; init; } =
        program => Path.IsPathRooted(AgentExecutableResolver.Resolve(AiCliOverride.Resolve(program, null).Command));
    /// <summary>What an ACP agent said it takes when it last started here.</summary>
    internal Func<string, AcpAgentSettings> SettingsOf { get; init; } = _ => AcpAgentSettings.Unknown;
    /// <summary>Why a backlog item waits, in words; and whether the user paused the project's.</summary>
    internal Func<BacklogItem, string?> WhyWaits { get; init; } = _ => null;
    internal Func<string, bool> IsPaused { get; init; } = _ => false;
    internal bool IsWindows { get; init; } = OperatingSystem.IsWindows();

    public ProjectTalkRpcHandler(HostWork host)
    {
        _host = host;
        Register(ProjectTalkCapabilityMethods.Options, RpcWork.Plumbing, (c, r, ct) => AnswerAsync(c, r, ProjectTalkCapabilityMethods.Options, async entry =>
            new ProjectTalkOptions(FolderOf(entry), await AgentsAsync(ct).ConfigureAwait(false)), ct));
        Register(ProjectTalkCapabilityMethods.Launch, RpcWork.Plumbing, (c, r, ct) => AnswerAsync(c, r, ProjectTalkCapabilityMethods.Launch, entry => LaunchAsync(r, entry, ct), ct));
    }

    private sealed class Refusal(string reason, string text) : Exception(text)
    {
        public string Reason { get; } = reason;
    }

    private async Task AnswerAsync(ServerClient client, JsonRpcRequest request, string method, Func<ProjectEntry, Task<object>> answer, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (request.IsNotification) return;
        try
        {
            if (await ProjectWorkRpcHandler.NamedAsync(client, request, Find, ct).ConfigureAwait(false) is not { } entry) return;
            await client.WriteResponseAsync(request.Id, await answer(entry).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
        catch (Refusal no)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, no.Message, new { reason = no.Reason }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, method, ex, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The programs of the backlog in a terminal, Claude in <c>/claude</c>, and the agents of <c>/acp</c>. Off the caller's thread:
    /// the first look for a program asks the user's shell for its PATH.
    /// </summary>
    private Task<IReadOnlyList<ProjectTalkAgent>> AgentsAsync(CancellationToken ct) => Task.Run<IReadOnlyList<ProjectTalkAgent>>(() =>
    {
        ProjectTalkAgent OfBacklog(string way, string agent) => new(way, agent, NameOf(agent), Missing(NameOf(agent), BacklogAgents.Argv(agent, "").Command, null),
            BacklogAgents.ModelsOf(agent), BacklogAgents.EffortsOf(agent), EffortInModel: agent == BacklogAgents.Agy);
        return
        [
            OfBacklog(ProjectTalkWays.Chat, BacklogAgents.Claude),
            .. AcpAgentRegistry.Agents.Where(a => a.Offered).Select(a =>
            {
                var takes = SettingsOf(a.Id);
                return new ProjectTalkAgent(ProjectTalkWays.Chat, a.Id, a.DisplayName, Missing(a.DisplayName, a.Executable, a.InstallHint), takes.Models, takes.Efforts);
            }),
            .. BacklogAgents.All.Select(a => OfBacklog(ProjectTalkWays.Terminal, a)),
        ];
    }, ct);

    private static string NameOf(string agent) =>
        agent == BacklogAgents.Claude ? "Claude" : AcpAgentRegistry.Find(agent)?.DisplayName ?? agent;

    private string? Missing(string name, string program, string? hint) =>
        Has(program) ? null : $"{name} is not installed on this host{(hint is null ? "" : $". {hint}")}";

    private async Task<object> LaunchAsync(JsonRpcRequest request, ProjectEntry entry, CancellationToken ct)
    {
        string? Given(string name) => request.GetStringParam(name) is { Length: > 0 } v
            ? v.Length <= MaxChoiceChars && !v.Any(char.IsControl) ? v : throw new Refusal(ProjectTalkRefusals.BadRequest, "Choose a program and a model this host offers")
            : null;
        var (way, agent, model, effort) = (Given("way"), Given("agent"), Given("model"), Given("effort"));
        var its = (await AgentsAsync(ct).ConfigureAwait(false)).FirstOrDefault(a => a.Way == way && a.Agent == agent)
            ?? throw new Refusal(ProjectTalkRefusals.BadRequest, "This host cannot hold such a talk");
        if (its.Missing is { } missing) throw new Refusal(ProjectTalkRefusals.NotInstalled, missing);
        if (model is not null && !its.Models.Contains(model)) throw new Refusal(ProjectTalkRefusals.BadRequest, $"{its.Name} has no such model here");
        if (effort is not null && !its.Efforts.Contains(effort)) throw new Refusal(ProjectTalkRefusals.BadRequest, $"{its.Name} has no such effort here");
        if (its.EffortInModel && model is not null && effort is not null)
            throw new Refusal(ProjectTalkRefusals.BadRequest, $"The name of a model of {its.Name} says its effort; give one or the other");
        if (FolderOf(entry) is not { } folder) throw new Refusal(ProjectTalkRefusals.NoFolder, "The project has no folder on this host now");

        var moment = await _host.NowAsync([entry], ct).ConfigureAwait(false);
        var brief = ProjectBrief.Of(moment, moment.Projects[0], WhyWaits, IsPaused(entry.Key));
        var opening = ProjectBrief.Opening(entry.Name);
        var name = $"Plan work: {ProjectBrief.Clean(entry.Name, 60)}";
        // The opening first: it is what a list of chats shows, and no program takes it for a command.
        var both = $"{opening}\n\n{brief}";

        if (agent == BacklogAgents.Claude)
        {
            // Claude Code's own way for context: it stays through a compaction, and a resume from its arguments (ClaudeResumeArgv).
            // It is too long for the record a running terminal keeps of itself: after a crash the conversation comes back without it.
            string[] told = ["--append-system-prompt", ProjectBrief.ForCommandLine(brief, IsWindows)];
            var (command, args) = BacklogAgents.Argv(agent, way == ProjectTalkWays.Terminal ? opening : "", model, effort);
            return way == ProjectTalkWays.Terminal
                ? new ProjectTalkLaunch("pty", command, [.. told, .. args], null, null, null, folder, name)
                : new ProjectTalkLaunch("claude", null, [.. args, .. told], opening, null, null, folder, name);
        }
        if (way == ProjectTalkWays.Terminal)
        {
            var (command, args) = BacklogAgents.Argv(agent!, ProjectBrief.ForCommandLine(both, IsWindows), model, effort);
            return new ProjectTalkLaunch("pty", command, args, null, null, null, folder, name);
        }
        return new ProjectTalkLaunch("acp", agent, [], both, model, effort, folder, name);
    }
}
