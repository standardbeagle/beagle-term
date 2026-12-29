using System.Text;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The user's own <c>agy</c>, for when the Claude account would run out. agy has no switch that keeps it to reading, so it is run
/// in an empty folder of its own as an agent that has one tool, <c>read_file</c>, and may read that folder and the copy of the code only
/// (measured with 1.6.4: links and <c>..</c> out of them are refused too). The copy is never a workspace of agy's: that would run the
/// project's hooks and MCP servers, tools or not. It can't search, so it is given the list of the files.
/// </summary>
/// <param name="leading">Arguments before the CLI's own: the script, when the executable is its interpreter.</param>
internal sealed class AgyPlanWriter(string executable, TimeProvider? time = null, string[]? leading = null) : IPlanWriter
{
    internal const string Model = "gemini-4-neon-high";
    internal const string AgentName = "beagle-planner";
    internal static readonly Version Since = new(1, 6, 4);
    internal const int MaxFiles = 20_000;
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(30);
    /// <summary>What agy's answer comes wrapped in, over the answer itself.</summary>
    private const int MaxOutput = 4 * ClaudePlanWriter.MaxAnswer;

    /// <summary>Null, said once in the log, on a host where it can't be used.</summary>
    internal static AgyPlanWriter? Detect()
    {
        var path = AgentExecutableResolver.Resolve(BacklogAgents.Agy);
        var why = OperatingSystem.IsWindows() ? "agy has not been shown to keep to reading on Windows"
            : !Path.IsPathRooted(path) || !File.Exists(path) ? "no agy CLI on this host" : null;
        ServerLog.Log($"backlog: when the Claude account is short, plans are {(why is null ? $"written by agy ({Model})" : $"not written ({why})")}");
        return why is null ? new AgyPlanWriter(path) : null;
    }

    public async Task<PlanAnswer> WriteAsync(PlanRequest request, string folder, string commit, CancellationToken ct)
    {
        var (text, why, use, begun) = await AskAsync(folder, ClaudePlanWriter.SystemPrompt, ClaudePlanWriter.Question(request), ct, request.Pictures?.Folder).ConfigureAwait(false);
        if (text is null) return new(null, why, use, begun);
        var (plan, problem) = ClaudePlanWriter.Read(text, commit, (time ?? TimeProvider.System).GetUtcNow().UtcDateTime, Model);
        return new(plan, problem, use);
    }

    public async Task<OverviewAnswer> LookOverAsync(OverviewRequest request, string folder, CancellationToken ct)
    {
        var (text, why, use, begun) = await AskAsync(folder, BacklogOverview.SystemPrompt, BacklogOverview.Question(request), ct).ConfigureAwait(false);
        if (text is null) return new(null, why, use, begun);
        var notes = BacklogOverview.Read(text, request);
        return new(notes, notes is null ? "The planning agent's answer was not an overview" : null, use);
    }

    private async Task<(string? Text, string? Problem, PlanUse? Use, bool Begun)> AskAsync(string copy, string system, string question, CancellationToken ct, string? pictures = null)
    {
        // The folder is named in agy's permission rules, where these mean something else than themselves.
        if ((copy + pictures).Any(c => char.IsControl(c) || "()[]{}*?!,\"'`\\".Contains(c)))
            return (null, "agy can't be kept to reading a folder with this name", null, false);
        if (!await KeepsToReadingAsync(ct).ConfigureAwait(false)) return (null, "The agy on this host can't be kept to reading the project; update it", null, false);
        var own = Directory.CreateTempSubdirectory("beagle-plan-").FullName; // for this user only
        try
        {
            var agents = Path.Combine(own, ".agents", "agents");
            Directory.CreateDirectory(agents);
            await File.WriteAllTextAsync(Path.Combine(agents, AgentName + ".md"), AgentFile(copy, system, pictures), ct).ConfigureAwait(false);
            await File.WriteAllLinesAsync(Path.Combine(own, "files.txt"), FilesOf(copy), ct).ConfigureAwait(false);
            // Not on the command line, which every user of the host can read.
            await File.WriteAllTextAsync(Path.Combine(own, "question.txt"), question, ct).ConfigureAwait(false);
            var ran = await ProcessRunner.RunCappedAsync(executable, [.. leading ?? [], .. Arguments(copy, own, pictures)], ct, new ProcessRunner.Options
            {
                WorkingDirectory = own, Timeout = ClaudePlanWriter.Timeout, MaxOutputBytes = MaxOutput, NullStandardInput = true, OutputEncoding = Encoding.UTF8,
                // Not a terminal of this daemon: nothing a hook could report for, and no identity to borrow.
                WithoutEnvironment = ["BEAGLE_PROCESS_ID", "BEAGLE_PROCESS_TOKEN", "TMUX", "TMUX_PANE"],
            }).ConfigureAwait(false);
            if (ran.TimedOut) ServerLog.Log($"backlog plan: agy gave no answer in {ClaudePlanWriter.Timeout.TotalSeconds:0}s");
            else if (ran.ExitCode != 0) ServerLog.Log($"backlog plan: agy exited {ran.ExitCode}");
            var (text, use) = Opened(ran.Stdout);
            if (ran.TimedOut || ran.ExitCode != 0) text = null;
            return (text, text is not null ? null : Refused(ran.Stdout) ? "The planning agent tried to read a file outside the project" : "The planning agent gave no answer", use, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"backlog plan: agy could not run ({ex.GetType().Name})");
            return (null, "The planning agent could not be started", null, false);
        }
        finally
        {
            try { Directory.Delete(own, recursive: true); } catch (Exception ex) { ServerLog.Log($"backlog plan: {own} was not removed ({ex.GetType().Name})"); }
        }
    }

    private volatile bool _keepsToReading;

    /// <summary>Whether agy is new enough. Asked again until it is: the CLI updates itself.</summary>
    private async Task<bool> KeepsToReadingAsync(CancellationToken ct)
    {
        if (_keepsToReading) return true;
        try
        {
            var said = await ProcessRunner.RunCappedAsync(executable, [.. leading ?? [], "--version"], ct,
                new ProcessRunner.Options { Timeout = VersionTimeout, NullStandardInput = true, MaxOutputBytes = 4096 }).ConfigureAwait(false);
            return _keepsToReading = said.ExitCode == 0 && Version.TryParse(said.Stdout.Trim(), out var version) && version >= Since;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"backlog plan: agy could not run ({ex.GetType().Name})");
            return false;
        }
    }

    /// <summary>agy ends its whole run with an empty answer when it is refused one file.</summary>
    private static bool Refused(string answer)
    {
        try
        {
            using var doc = JsonDocument.Parse(answer);
            return doc.RootElement is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("denied_actions", out var denied)
                && denied.ValueKind == JsonValueKind.Array && denied.GetArrayLength() > 0;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Never <c>--add-dir</c> for the copy: it would run the project's hooks.</summary>
    internal static List<string> Arguments(string copy, string own, string? pictures = null) =>
    [
        "--no-server", "--agent", AgentName, "--model", Model, "--output-format", "json",
        "--settings", JsonSerializer.Serialize(new
        {
            agentMode = "",
            permissions = new
            {
                allow = new[] { copy, own, pictures }.OfType<string>().Select(f => $"read_file({f})").ToArray(),
                deny = new[] { "command(*)", "write_file(*)", "edit_file(*)", "mcp(*)", "read_url(*)" },
            },
        }),
        "-p", $"Read question.txt in this folder ({own}) and answer it as you were told.",
    ];

    /// <summary>The budget is what gets an answer in time: without it, it read on for as long as it was let.</summary>
    internal static string AgentFile(string copy, string system, string? pictures = null) =>
        $"""
        ---
        name: {AgentName}
        description: Reads code and answers.
        tools: [read_file]
        excludeDefaultComponents: true
        inheritCustomizations: false
        ---
        {system}
        The repository is in {copy}; read its files by absolute path. You cannot search it: files.txt, in the folder you are in, names every file, one path per line. Read at most 25 files, and of a long file only the lines you need: you have ten minutes, and an answer that comes later is lost. You can read nothing outside {(pictures is null ? "these two folders" : $"these two folders and {pictures}, which has the pictures attached to the task")}, and trying to ends your work without an answer: when the task names a file anywhere else, do not open it: what could be read of it is in question.txt. When you know enough, answer.

        """;

    internal static IReadOnlyList<string> FilesOf(string copy)
    {
        var files = Directory.EnumerateFiles(copy, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Select(f => Path.GetRelativePath(copy, f)).Where(f => f != ".git" && !f.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !f.Any(char.IsControl))
            .Take(MaxFiles + 1).ToList();
        var more = files.Count > MaxFiles;
        if (more) files.RemoveAt(MaxFiles);
        files.Sort(StringComparer.Ordinal);
        if (more) files.Add("(and more)");
        return files;
    }

    /// <summary>What agy's JSON answer says, and what it used. An empty one is what it gives when it was refused something.</summary>
    internal static (string? Text, PlanUse? Use) Opened(string answer)
    {
        try
        {
            using var doc = JsonDocument.Parse(answer);
            var o = doc.RootElement;
            if (o.ValueKind != JsonValueKind.Object) return (null, null);
            var use = o.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object
                ? new PlanUse(1, ClaudePlanWriter.Number(o, "duration_seconds"), (long)ClaudePlanWriter.Number(u, "input_tokens"),
                    (long)ClaudePlanWriter.Number(u, "cache_read_tokens"), (long)ClaudePlanWriter.Number(u, "output_tokens"), null) : null;
            var text = o.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() == "SUCCESS"
                && o.TryGetProperty("response", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            return (text is { Length: > 0 and <= ClaudePlanWriter.MaxAnswer } ? text : null, use);
        }
        catch (JsonException) { return (null, null); }
    }
}
