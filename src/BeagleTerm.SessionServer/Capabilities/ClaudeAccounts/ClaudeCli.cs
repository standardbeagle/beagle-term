using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities.AiUsage;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;

/// <summary>A Claude Code config folder on this host. The default one is reached with <c>CLAUDE_CONFIG_DIR</c> unset: Claude
/// Code then keeps its state file beside <c>~/.claude</c>, not in it.</summary>
/// <param name="Dir">Where it really is: two names for a folder are one folder.</param>
internal sealed record ClaudeFolder(string Dir, string Name, bool IsDefault)
{
    /// <summary>
    /// What Claude Code is told, where a chat runs on the folder under another name (through a link): it may keep the
    /// sign-in under the name it was given, and the chat looks there.
    /// </summary>
    public string? NamedAs { get; init; }
}

/// <summary>Who a folder is signed in as. <paramref name="Read"/> false: Claude Code could not say, which is not "signed out".</summary>
internal sealed record ClaudeWho(string? Email, bool Read)
{
    public static readonly ClaudeWho Unread = new(null, false);
}

/// <summary>A running <c>claude auth login</c>.</summary>
internal interface IClaudeLoginProcess : IDisposable
{
    /// <summary>The link Claude Code asked a browser to open; null when it ended, or did not ask in time.</summary>
    Task<string?> LinkAsync(CancellationToken ct);
    /// <summary>Its exit code.</summary>
    Task<int> ExitAsync(CancellationToken ct);
    void Kill();
}

/// <summary>What the capability asks of Claude Code and ai-usage on this host; tests fake it.</summary>
internal interface IClaudeCli
{
    bool Installed { get; }
    Task<ClaudeWho> WhoAsync(ClaudeFolder folder, CancellationToken ct);
    /// <param name="email">The account its page is filled in with; null: none.</param>
    IClaudeLoginProcess StartLogin(ClaudeFolder folder, string? email);
    /// <summary><c>ai-usage pace --json</c>'s output; null when it is not here or did not answer.</summary>
    Task<string?> UsageAsync(CancellationToken ct);
}

/// <summary>
/// Runs Claude Code's own commands. It never opens a sign-in file: who a folder is signed in as is what
/// <c>claude auth status --json</c> says, and signing in is <c>claude auth login</c>, which writes the folder itself.
/// </summary>
internal sealed class ClaudeCli(Func<string, string?>? find = null) : IClaudeCli
{
    private readonly Func<string, string?> _find = find ?? HostTool.Find;

    internal static readonly TimeSpan StatusBudget = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan LinkBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Windows: read by bctl as <c>$BROWSER</c> (tools/bctl/open.go): the address goes into this file and to no window.
    /// </summary>
    internal const string LinkFileVariable = "BEAGLE_OPEN_URL_FILE";

    /// <summary>A key or token in the daemon's environment would answer for the folder instead of its sign-in.</summary>
    private static readonly string[] NotTheFolders =
        ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDECODE"];

    public bool Installed => _find("claude") is not null;

    internal static ProcessStartInfo StartInfo(string file, ClaudeFolder folder, params string[] args)
    {
        var psi = HostTool.StartInfo(file, args);
        foreach (var name in NotTheFolders) psi.Environment.Remove(name);
        if (folder.IsDefault) psi.Environment.Remove("CLAUDE_CONFIG_DIR");
        else psi.Environment["CLAUDE_CONFIG_DIR"] = folder.NamedAs ?? folder.Dir;
        return psi;
    }

    public async Task<ClaudeWho> WhoAsync(ClaudeFolder folder, CancellationToken ct)
    {
        if (_find("claude") is not { } claude) return ClaudeWho.Unread;
        var said = await HostTool.RunAsync(StartInfo(claude, folder, "auth", "status", "--json"), StatusBudget, ct).ConfigureAwait(false);
        return said is null ? ClaudeWho.Unread : ParseWho(said.Text);
    }

    /// <summary>The account in <c>claude auth status --json</c>: its email and nothing else.</summary>
    internal static ClaudeWho ParseWho(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("loggedIn", out var l)) return ClaudeWho.Unread;
            if (l.ValueKind != JsonValueKind.True) return new ClaudeWho(null, l.ValueKind == JsonValueKind.False);
            var email = root.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            return ClaudeAccountRules.IsEmail(email) ? new ClaudeWho(email, true) : ClaudeWho.Unread;
        }
        catch (JsonException) { return ClaudeWho.Unread; }
    }

    public Task<string?> UsageAsync(CancellationToken ct) => new AiUsageCli(_find).PaceAsync(ct);

    public IClaudeLoginProcess StartLogin(ClaudeFolder folder, string? email)
    {
        if (_find("claude") is not { } claude) throw new ClaudeLoginRefused("no-claude");
        var psi = StartInfo(claude, folder, ["auth", "login", "--claudeai", .. email is null ? Array.Empty<string>() : ["--email", email]]);
        var scratch = Directory.CreateTempSubdirectory("beagle-login-").FullName;
        var link = Path.Combine(scratch, "link");
        try
        {
            psi.Environment["BROWSER"] = LinkTaker(scratch, link);
            psi.Environment[LinkFileVariable] = link;
            return new LoginProcess(Process.Start(psi) ?? throw new ClaudeLoginRefused("not-started"), scratch, link);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or ClaudeLoginRefused)
        {
            Directory.Delete(scratch, recursive: true);
            throw ex as ClaudeLoginRefused ?? new ClaudeLoginRefused("not-started");
        }
    }

    /// <summary>
    /// The program Claude Code hands its link to, as the browser it means to open: it puts the link in a file, whole or not at
    /// all, for this daemon, which has the account's own browser profile opened for it.
    /// </summary>
    private static string LinkTaker(string scratch, string link)
    {
        if (OperatingSystem.IsWindows())
        {
            var bctl = Path.Combine(AppContext.BaseDirectory, CliTool.FileName);
            return File.Exists(bctl) ? bctl : throw new ClaudeLoginRefused("no-bctl");
        }
        // Not bctl: it is not beside every build, and this needs nothing. The folder is this user's alone (0700).
        var script = Path.Combine(scratch, "take-link");
        File.WriteAllText(script, $"#!/bin/sh\nprintf %s \"$1\" >'{link}.new' && mv '{link}.new' '{link}'\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    private sealed class LoginProcess : IClaudeLoginProcess
    {
        private readonly Process _process;
        private readonly string _scratch;
        private readonly string _link;

        public LoginProcess(Process process, string scratch, string link)
        {
            (_process, _scratch, _link) = (process, scratch, link);
            // Its output holds the link and nothing we need; drained so it never blocks on a full pipe, and never logged.
            _ = Drain(process.StandardOutput.BaseStream);
            _ = Drain(process.StandardError.BaseStream);
        }

        private static async Task Drain(Stream s)
        {
            try { await s.CopyToAsync(Stream.Null).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        }

        public async Task<string?> LinkAsync(CancellationToken ct)
        {
            var until = DateTime.UtcNow + LinkBudget;
            while (DateTime.UtcNow < until)
            {
                if (File.Exists(_link))
                {
                    try { return (await File.ReadAllTextAsync(_link, ct).ConfigureAwait(false)).Trim(); }
                    catch (IOException) { }
                }
                else if (_process.HasExited) return null;
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            return null;
        }

        public async Task<int> ExitAsync(CancellationToken ct)
        {
            await _process.WaitForExitAsync(ct).ConfigureAwait(false);
            return _process.ExitCode;
        }

        public void Kill() => HostTool.KillTree(_process);

        public void Dispose()
        {
            Kill();
            _process.Dispose();
            try { Directory.Delete(_scratch, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>A sign-in that was not started; <paramref name="reason"/> is a key of <see cref="BeagleTerm.Capabilities.ClaudeAccountReasons.Words"/>.</summary>
internal sealed class ClaudeLoginRefused(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}
