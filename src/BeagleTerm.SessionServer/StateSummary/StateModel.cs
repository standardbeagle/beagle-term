using System.Diagnostics;
using System.Text;
using BeagleTerm.Acp;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.StateSummary;

/// <summary>A model that reads a prompt and answers with text: the one thing the summarizer needs of a model.</summary>
internal interface IStateModel
{
    /// <summary>The model's id, shown beside every guess it makes.</summary>
    string Model { get; }

    /// <summary>The answer, or null when there was none (a failure is logged by the model, never thrown).</summary>
    Task<string?> AskAsync(string system, string prompt, CancellationToken ct);
}

/// <summary>
/// The user's own <c>claude</c> CLI, in print mode: <c>claude -p --model claude-haiku-5-5</c>, no tools, no MCP
/// servers, no session saved, run in an empty directory so no project's CLAUDE.md is read. It signs in the way the
/// user's CLI already does. When this host's session server holds an <c>ANTHROPIC_API_KEY</c> (Settings &gt;
/// Secrets), that key is handed to the CLI in its environment and it runs <c>--bare</c> (no hooks, no plugins, API key
/// only) — the key never appears in an argument, a log or the prompt.
///
/// <para>
/// Nothing is installed for this: no CLI on this host means no summarizer (<see cref="Detect"/>). The prompt is
/// written on stdin, never in the argument list (<c>ps</c> shows arguments to every user).
/// </para>
/// </summary>
internal sealed class ClaudeCliStateModel : IStateModel
{
    internal const string DefaultModel = "claude-haiku-5-5";
    internal const string ApiKeySecret = "ANTHROPIC_API_KEY";

    /// <summary>One call's bound: a cheap model answering two fields takes seconds; a hung one must not hold the slot.</summary>
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(45);

    /// <summary>The most of an answer read: two fields of JSON.</summary>
    internal const int MaxAnswerChars = 4096;

    private readonly string _executable;
    private readonly Func<string?> _apiKey;
    private readonly string _label;
    private readonly TimeSpan _timeout;
    private readonly int _maxAnswer;

    /// <param name="label">Whose questions these are, in the log.</param>
    /// <param name="leading">Arguments before the CLI's own: the script, when the executable is its interpreter.</param>
    /// <param name="maxAnswer">The most of an answer read.</param>
    public ClaudeCliStateModel(string executable, string model, Func<string?> apiKey, string label = "state summary", TimeSpan? timeout = null,
        string[]? leading = null, int maxAnswer = MaxAnswerChars)
    {
        _maxAnswer = maxAnswer;
        Leading = leading ?? [];
        _label = label;
        _timeout = timeout ?? CallTimeout;
        _executable = executable;
        Model = model;
        _apiKey = apiKey;
    }

    public string Model { get; }
    internal string[] Leading { get; }
    internal bool HasKey => _apiKey() is not null;

    /// <summary>
    /// The model to use on this host, or null — with the reason — when there is none: the summarizer is off.
    /// <paramref name="resolve"/> finds the CLI the way the daemon finds every agent CLI (the user's shell PATH).
    /// <paramref name="cli"/> is the command line to run in place of <c>claude</c>.
    /// </summary>
    internal static (IStateModel? Model, string Why) Detect(string? model = null, Func<string, string>? resolve = null,
        string label = "state summary", TimeSpan? timeout = null, (string Command, string[] Args)? cli = null,
        int maxAnswer = MaxAnswerChars)
    {
        var (command, leading) = cli ?? ("claude", []);
        var path = (resolve ?? (c => AgentExecutableResolver.Resolve(c)))(command);
        if (!Path.IsPathRooted(path) || !File.Exists(path))
            return (null, "no claude CLI on this host");
        var chosen = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
        return (new ClaudeCliStateModel(path, chosen, HeldApiKey, label, timeout, leading, maxAnswer),
            HeldApiKey() is null ? $"claude CLI ({chosen}, its own sign-in)" : $"claude CLI ({chosen}, the stored {ApiKeySecret})");
    }

    /// <summary>The value of a held <c>ANTHROPIC_API_KEY</c> (by name or alias), or null.</summary>
    private static string? HeldApiKey()
    {
        var (found, _, conflicts) = SecretLeaseCache.Process.Resolve([ApiKeySecret]);
        return conflicts.Count == 0 && found.Count == 1 ? found[0].Value : null;
    }

    /// <summary>The CLI's arguments: never the prompt, never a key.</summary>
    internal static List<string> Arguments(string model, string system, bool bare, string tools = "", string format = "text", bool restricted = false, string? alsoReads = null)
    {
        var args = new List<string>();
        if (bare) args.Add("--bare");
        if (restricted) args.Add(Restricted);
        // Takes every argument up to the next option.
        if (alsoReads is not null) args.AddRange(["--add-dir", alsoReads]);
        args.AddRange(["-p", "--model", model, "--output-format", format, "--tools", tools, "--strict-mcp-config",
            "--no-session-persistence", "--system-prompt", system]);
        return args;
    }

    /// <summary>
    /// Ignores the settings of the user and of the project, whose hooks would run commands, and keeps the file tools inside the
    /// folder. For a call in a project's folder.
    /// </summary>
    internal const string Restricted = "--restricted";
    private volatile bool _hasRestricted;

    /// <summary>Whether the CLI knows <see cref="Restricted"/>; an older one refuses it. Asked again until it does: the CLI updates itself.</summary>
    internal async Task<bool> HasRestrictedAsync(CancellationToken ct)
    {
        if (_hasRestricted) return true;
        try
        {
            var help = await ProcessRunner.RunCappedAsync(LaunchDirectory.Program(_executable), [.. Leading, "--help"], ct,
                new ProcessRunner.Options { Timeout = CallTimeout, NullStandardInput = true, MaxOutputBytes = 1 << 20 }).ConfigureAwait(false);
            return _hasRestricted = help.ExitCode == 0 && help.Stdout.Contains(Restricted, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"{_label}: claude could not run ({ex.GetType().Name})");
            return false;
        }
    }

    public Task<string?> AskAsync(string system, string prompt, CancellationToken ct) => AskInAsync(null, "", system, prompt, ct);

    /// <summary>Why the CLI can't run on <paramref name="account"/> (null the daemon's own) in <paramref name="folder"/>, for a person; null when it can.</summary>
    internal static string? WhyNotOn(string? account, string folder)
    {
        var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(v => (string)v.Key, v => (string?)v.Value ?? "");
        if (account is not null) ClaudeConversationAccount.Apply(environment, account);
        return ClaudeAccountMount.WhyNot(environment, folder);
    }

    /// <summary>The same in a folder the model may look around in with <paramref name="tools"/>; null: an empty one, made for the call. With <c>json</c> as <paramref name="format"/> the answer comes with what it used. <paramref name="account"/> is the config folder it runs in, null the daemon's own. <paramref name="alsoReads"/> is one more folder the tools may read.</summary>
    internal async Task<string?> AskInAsync(string? folder, string tools, string system, string prompt, CancellationToken ct, string format = "text", bool restricted = false, string? account = null, string? alsoReads = null)
    {
        var key = _apiKey();
        using var own = new TempFolder("state-summary");
        var dir = folder ?? own.FullName;
        if (WhyNotOn(account, dir) is { } why)
        {
            ServerLog.Log($"{_label}: {why}");
            return null;
        }
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(_executable))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = dir,
            StandardInputEncoding = BeagleTerm.Utilities.ProcessRunner.StdinEncoding,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in Leading) psi.ArgumentList.Add(a);
        foreach (var a in Arguments(Model, system, bare: key is not null, tools, format, restricted, alsoReads)) psi.ArgumentList.Add(a);
        // Not a terminal of this daemon: nothing a hook could report for, and no identity to borrow.
        foreach (var v in new[] { "BEAGLE_PROCESS_ID", "BEAGLE_PROCESS_TOKEN", "TMUX", "TMUX_PANE", "CLAUDE_CODE_PLUGIN_DIRS" })
            psi.Environment.Remove(v);
        if (key is not null) psi.Environment[ApiKeySecret] = key;
        if (account is not null) ClaudeConversationAccount.Apply(psi.Environment!, account);
        // The CLI makes a folder here named after its working directory, and never removes it.
        psi.Environment["CLAUDE_CODE_TMPDIR"] = Directory.CreateDirectory(Path.Combine(own.FullName, "tmp")).FullName;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null) return null;
            await proc.StandardInput.WriteAsync(prompt.AsMemory(), timeout.Token).ConfigureAwait(false);
            proc.StandardInput.Close();
            var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
            var answer = await ReadBoundedAsync(proc.StandardOutput, _maxAnswer, timeout.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            if (proc.ExitCode != 0)
            {
                var err = await stderr.ConfigureAwait(false);
                // The CLI's own words, bounded and redacted: they may quote the request, never the key (it is not in it).
                ServerLog.Log($"{_label}: claude exited {proc.ExitCode}: {ScreenRedactor.Redact(err.Length > 200 ? err[..200] : err).ReplaceLineEndings(" ")}");
                return null;
            }
            return answer;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ServerLog.Log($"{_label}: claude gave no answer in {_timeout.TotalSeconds:0}s");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"{_label}: claude could not run ({ex.GetType().Name})");
            return null;
        }
        finally
        {
            if (proc is not null) await EndAsync(proc).ConfigureAwait(false);
            proc?.Dispose();
        }
    }

    /// <summary>How long a killed CLI has to be gone.</summary>
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(5);

    /// <summary>Kills the CLI if it still runs, and waits until it is gone: what it still wrote would keep its folder from being deleted.</summary>
    private static async Task EndAsync(Process proc)
    {
        try
        {
            if (proc.HasExited) return;
            proc.Kill(entireProcessTree: true);
            using var limit = new CancellationTokenSource(KillWait);
            await proc.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch { /* already gone, or it will not go: the folder then stays on record and is removed after the next start */ }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int max, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new char[1024];
        int n;
        while ((n = await reader.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false)) > 0)
            if (sb.Length < max) sb.Append(buf, 0, Math.Min(n, max - sb.Length));
        return sb.ToString();
    }
}
