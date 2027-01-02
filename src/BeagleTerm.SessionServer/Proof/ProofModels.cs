using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Acp;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Proof;

/// <summary>A model that answers from what it is given and can do nothing else: what it reads was written by agents.</summary>
internal interface IProofModel
{
    /// <summary>The answer, or why there is none, in words for the user.</summary>
    Task<(string? Text, string? Problem)> AskAsync(string model, string instructions, string question, CancellationToken ct);
}

/// <summary>Which program and model writes or reviews: <c>agy:gemini-4-neon-high</c>. No Claude: it gathers the facts, and does not write the text.</summary>
internal sealed record ProofModelName(string Cli, string Model)
{
    internal const string Agy = "agy", Codex = "codex";

    public override string ToString() => $"{Cli}:{Model}";

    internal static ProofModelName Parse(string? text) =>
        text?.Split(':', 2) is [Agy or Codex, { Length: > 0 and <= 80 } model] parts && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            && model[0] != '-' && !model.Contains("claude", StringComparison.OrdinalIgnoreCase)
            ? new(parts[0], model)
            : throw new FormatException("a model is written as agy:MODEL or codex:MODEL, such as agy:gemini-4-neon-high, and is none of Claude's");

    /// <summary>The user's own program on this host.</summary>
    internal static IProofModel Of(string cli) => cli == Codex ? new CodexProofModel() : new AgyProofModel();
}

internal sealed class AgyProofModel : IProofModel
{
    public async Task<(string? Text, string? Problem)> AskAsync(string model, string instructions, string question, CancellationToken ct)
    {
        var (path, why) = ReadOnlyAgy.Find();
        if (path is null) return (null, why);
        // It reads a folder, and here there is nothing to read but the question.
        using var nothing = new TempFolder("proof");
        var (text, problem, _, _) = await new ReadOnlyAgy(path, "proof", "writing model").AskAsync(new("beagle-writer", model, instructions, question, nothing.FullName), ct).ConfigureAwait(false);
        return (text, problem);
    }
}

/// <summary>
/// The user's own <c>codex</c>, with the text alone: its shell, plugins, web and every MCP server of the user's configuration are off (measured with
/// 0.180). The configuration itself stays, since it can hold the way codex signs in. <c>mcp_servers={}</c> would not do: it adds to what is there.
/// </summary>
internal sealed partial class CodexProofModel : IProofModel
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);
    private static readonly string[] Off = ["shell_tool", "unified_exec", "code_mode_host", "apps", "plugins", "hooks", "browser_use", "computer_use", "image_generation", "multi_agent", "view_image", "goals"];

    public async Task<(string? Text, string? Problem)> AskAsync(string model, string instructions, string question, CancellationToken ct)
    {
        var path = AgentExecutableResolver.Resolve(ProofModelName.Codex);
        if (!Path.IsPathRooted(path) || !File.Exists(path)) return (null, "no codex CLI on this host");
        using var own = new TempFolder("proof");
        try
        {
            var listed = await ProcessRunner.RunCappedAsync(path, ["mcp", "list", "--json"], ct, Run(own, TimeSpan.FromSeconds(30)) with { NullStandardInput = true }).ConfigureAwait(false);
            if (listed.ExitCode != 0 || ServersIn(listed.Stdout) is not { } servers) return (null, "The codex on this host can't be kept to the text");
            var answer = Path.Combine(own.FullName, "answer.txt");
            var ran = await ProcessRunner.RunCappedAsync(path, Arguments(model, own.FullName, answer, servers), ct, Run(own, Timeout) with { StandardInput = instructions + "\n\n" + question }).ConfigureAwait(false);
            if (ran.TimedOut || ran.ExitCode != 0 || !File.Exists(answer) || new FileInfo(answer).Length is 0 or > ClaudePlanWriter.MaxAnswer)
            {
                ServerLog.Log($"proof: codex gave no answer (exit {ran.ExitCode}{(ran.TimedOut ? ", timed out" : "")})");
                return (null, "codex gave no answer");
            }
            return (await File.ReadAllTextAsync(answer, ct).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"proof: codex could not run ({ex.GetType().Name})");
            return (null, "codex could not be started");
        }

        static ProcessRunner.Options Run(TempFolder own, TimeSpan timeout) => new()
        {
            WorkingDirectory = own.FullName, Timeout = timeout, MaxOutputBytes = 1 << 20, OutputEncoding = Encoding.UTF8,
            WithoutEnvironment = ["BEAGLE_PROCESS_ID", "BEAGLE_PROCESS_TOKEN", "TMUX", "TMUX_PANE"],
        };
    }

    internal static List<string> Arguments(string model, string own, string answer, IReadOnlyList<string> servers) =>
    [
        "exec", "--model", model, "--effort", "medium", "--ephemeral", "--ignore-rules", "--skip-git-repo-check", "--sandbox", "read-only",
        "--web-search", "disabled", "--no-subagents", "--no-read-memories", "--color", "never",
        .. Off.SelectMany(f => new[] { "--disable", f }), .. servers.SelectMany(s => new[] { "-c", $"mcp_servers.{s}.enabled=false" }),
        "-C", own, "-o", answer, "-",
    ];

    /// <summary>Null: they can't be told, or one has a name that can't be switched off this way.</summary>
    internal static IReadOnlyList<string>? ServersIn(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var names = doc.RootElement.EnumerateArray().Select(s => s.GetProperty("name").GetString() ?? "").ToList();
            return names.All(n => Plain().IsMatch(n)) ? names : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { return null; }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Plain();
}
