using System.Reflection;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What a BeagleTerm terminal tells the programs running in it — one answer, from one file.
///
/// <para>
/// A program picks what to emit from what the terminal says it is: hyperlinks, colour, images,
/// keyboard protocol. BeagleTerm used to say nothing coherent. <c>TERM</c> and <c>COLORTERM</c>
/// were set here, nothing named the terminal, XTVERSION went unanswered, and every pane also
/// claimed to be tmux — so agy decided it was inside a real tmux, turned OSC 8 off and printed its
/// 704-character sign-in URL hard-wrapped across five rows instead of one clickable link.
/// </para>
/// <para>
/// The identity lives in <c>src/BeagleTerm.Frontend/terminal-identity.json</c>, embedded here and
/// imported by the frontend (which answers XTVERSION from it), so the environment and the escape
/// sequence replies cannot disagree. Add a capability there, not as a variable set somewhere else.
/// </para>
/// </summary>
internal static class TerminalIdentity
{
    public const string ForceHyperlinkVar = "FORCE_HYPERLINK";

    internal sealed record Spec(string Name, string Version, string Term, string ColorTerm, bool Hyperlinks);

    public static Spec Current { get; } = Load();

    private static Spec Load()
    {
        using var stream = typeof(TerminalIdentity).Assembly.GetManifestResourceStream("terminal-identity.json")
            ?? throw new InvalidOperationException("terminal-identity.json is not embedded in the session server");
        return JsonSerializer.Deserialize<Spec>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("terminal-identity.json is empty");
    }

    /// <summary>
    /// Writes the identity into a PTY's environment, after the parent environment and the session's
    /// overlay have been copied in. <c>TERM</c>/<c>COLORTERM</c> always win: they describe the
    /// emulator, which is this one whatever launched the daemon. <c>TERM_PROGRAM</c> and its version
    /// overwrite an INHERITED value (a daemon started from VS Code's or Windows Terminal's shell
    /// would otherwise pass that terminal's name on) but not one the session set. A hyperlink
    /// choice the user made, inherited or on the session, stays theirs.
    /// </summary>
    public static void Apply(Dictionary<string, string> env, IReadOnlyDictionary<string, string?>? overlay, Spec? spec = null)
    {
        spec ??= Current;
        env["TERM"] = spec.Term;
        env["COLORTERM"] = spec.ColorTerm;
        if (!SetBySession(overlay, "TERM_PROGRAM")) env[Key(env, "TERM_PROGRAM")] = spec.Name;
        if (!SetBySession(overlay, "TERM_PROGRAM_VERSION")) env[Key(env, "TERM_PROGRAM_VERSION")] = spec.Version;
        if (spec.Hyperlinks && !SetBySession(overlay, ForceHyperlinkVar) && Lookup(env, ForceHyperlinkVar) is null)
            env[ForceHyperlinkVar] = "1";
    }

    private static StringComparison NameComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool SetBySession(IReadOnlyDictionary<string, string?>? overlay, string name) =>
        overlay?.Keys.Any(k => string.Equals(k, name, NameComparison)) == true;

    private static string Key(Dictionary<string, string> env, string name) =>
        env.Keys.FirstOrDefault(k => string.Equals(k, name, NameComparison)) ?? name;

    private static string? Lookup(Dictionary<string, string> env, string name) =>
        env.TryGetValue(Key(env, name), out var value) ? value : null;
}
