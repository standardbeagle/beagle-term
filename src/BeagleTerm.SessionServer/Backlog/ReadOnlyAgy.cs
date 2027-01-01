using System.Text;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.Lifetimes;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What agy is asked, and what it may read for it, beside its own folder.</summary>
/// <param name="AgentName">The name of the agent it runs as; that agent has one tool, <c>read_file</c>.</param>
/// <param name="Instructions">What the agent is told about its work, before the question.</param>
/// <param name="Folder">What it reads. It can't search there, so it is given the list of the files.</param>
/// <param name="AlsoReads">A second folder, without a list; null: none.</param>
internal sealed record AgyQuestion(string AgentName, string Model, string Instructions, string Question, string Folder, string? AlsoReads = null);

/// <summary>
/// The user's own <c>agy</c>, kept to reading. It has no switch for that, so it is run in an empty folder of its own as an agent that has one
/// tool, <c>read_file</c>, and may read that folder and the ones it is asked about only (measured with 1.6.4: links and <c>..</c> out of them are
/// refused too). Those are never a workspace of agy's: that would run a project's hooks and MCP servers, tools or not.
/// </summary>
/// <param name="label">How its lines in the log begin.</param>
/// <param name="asked">Who is asked, in a problem's text: <c>planning agent</c>.</param>
/// <param name="leading">Arguments before the CLI's own: the script, when the executable is its interpreter.</param>
internal sealed class ReadOnlyAgy(string executable, string label, string asked, string[]? leading = null)
{
    private static readonly Version Since = new(1, 6, 4);
    private const int MaxFiles = 20_000;
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(30);
    /// <summary>What agy's answer comes wrapped in, over the answer itself.</summary>
    private const int MaxOutput = 4 * ClaudePlanWriter.MaxAnswer;

    /// <summary>The CLI on this host, or why it can't be used.</summary>
    internal static (string? Path, string? Why) Find()
    {
        var path = AgentExecutableResolver.Resolve(BacklogAgents.Agy);
        return OperatingSystem.IsWindows() ? (null, "agy has not been shown to keep to reading on Windows")
            : !Path.IsPathRooted(path) || !File.Exists(path) ? (null, "no agy CLI on this host") : (path, null);
    }

    /// <summary>The answer, or why there is none; <c>Begun</c> is false when agy was never asked.</summary>
    internal async Task<(string? Text, string? Problem, PlanUse? Use, bool Begun)> AskAsync(AgyQuestion question, CancellationToken ct)
    {
        // The folders are named in agy's permission rules, where these mean something else than themselves.
        if ((question.Folder + question.AlsoReads).Any(c => char.IsControl(c) || "()[]{}*?!,\"'`\\".Contains(c)))
            return (null, "agy can't be kept to reading a folder with this name", null, false);
        if (!await KeepsToReadingAsync(ct).ConfigureAwait(false)) return (null, "The agy on this host can't be kept to reading the project; update it", null, false);
        using var temp = new TempFolder("plan");
        var own = temp.FullName;
        try
        {
            var agents = Path.Combine(own, ".agents", "agents");
            Directory.CreateDirectory(agents);
            await File.WriteAllTextAsync(Path.Combine(agents, question.AgentName + ".md"), AgentFile(question.AgentName, question.Instructions), ct).ConfigureAwait(false);
            await File.WriteAllLinesAsync(Path.Combine(own, "files.txt"), FilesOf(question.Folder), ct).ConfigureAwait(false);
            // Not on the command line, which every user of the host can read.
            await File.WriteAllTextAsync(Path.Combine(own, "question.txt"), question.Question, ct).ConfigureAwait(false);
            var ran = await ProcessRunner.RunCappedAsync(executable, [.. leading ?? [], .. Arguments(question.AgentName, question.Model, own, question.Folder, question.AlsoReads)], ct, new ProcessRunner.Options
            {
                WorkingDirectory = own, Timeout = ClaudePlanWriter.Timeout, MaxOutputBytes = MaxOutput, NullStandardInput = true, OutputEncoding = Encoding.UTF8,
                // Not a terminal of this daemon: nothing a hook could report for, and no identity to borrow.
                WithoutEnvironment = ["BEAGLE_PROCESS_ID", "BEAGLE_PROCESS_TOKEN", "TMUX", "TMUX_PANE"],
            }).ConfigureAwait(false);
            if (ran.TimedOut) ServerLog.Log($"{label}: agy gave no answer in {ClaudePlanWriter.Timeout.TotalSeconds:0}s");
            else if (ran.ExitCode != 0) ServerLog.Log($"{label}: agy exited {ran.ExitCode}");
            var (text, use) = Opened(ran.Stdout);
            if (ran.TimedOut || ran.ExitCode != 0) text = null;
            return (text, text is not null ? null : Refused(ran.Stdout) ? $"The {asked} tried to read a file outside the project" : $"The {asked} gave no answer", use, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"{label}: agy could not run ({ex.GetType().Name})");
            return (null, $"The {asked} could not be started", null, false);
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
            ServerLog.Log($"{label}: agy could not run ({ex.GetType().Name})");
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

    /// <summary>Never <c>--add-dir</c> for a folder: it would run the project's hooks.</summary>
    internal static List<string> Arguments(string agentName, string model, string own, string folder, string? alsoReads) =>
    [
        "--no-server", "--agent", agentName, "--model", model, "--output-format", "json",
        "--settings", JsonSerializer.Serialize(new
        {
            agentMode = "",
            permissions = new
            {
                allow = new[] { folder, own, alsoReads }.OfType<string>().Select(f => $"read_file({f})").ToArray(),
                deny = new[] { "command(*)", "write_file(*)", "edit_file(*)", "mcp(*)", "read_url(*)" },
            },
        }),
        "-p", $"Read question.txt in this folder ({own}) and answer it as you were told.",
    ];

    internal static string AgentFile(string agentName, string instructions) =>
        $"""
        ---
        name: {agentName}
        description: Reads code and answers.
        tools: [read_file]
        excludeDefaultComponents: true
        inheritCustomizations: false
        ---
        {instructions}

        """;

    private static IReadOnlyList<string> FilesOf(string copy)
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
    private static (string? Text, PlanUse? Use) Opened(string answer)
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
