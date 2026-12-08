namespace BeagleTerm.SessionServer;

/// <summary>
/// Chooses Claude Code's renderer for a terminal: its fullscreen (alternate-screen) renderer unless
/// told otherwise, with no setup and without writing anyone's config.
///
/// <para>
/// Claude Code has two renderers. The classic one writes the conversation into the terminal's normal
/// screen and scrollback and redraws its live region in place; the fullscreen one (settings key
/// <c>tui: "fullscreen"</c>, <c>/tui fullscreen</c>) draws on the alternate screen, keeps its own
/// virtualized history, and takes the mouse wheel for its own scrolling. Fullscreen is the one this
/// terminal serves best: the daemon paints a reattaching window from its own screen
/// (<c>PtyScreen</c>), which holds an alternate-screen program exactly, while the classic renderer's
/// history is scrollback the daemon keeps only <c>BEAGLE_SCREEN_SCROLLBACK</c> lines of and that
/// re-wraps on every resize. Claude Code also turns fullscreen off by itself on some hosts (Windows
/// over SSH, a failed start recorded by its boot canary) and asks the user to choose.
/// </para>
/// <para>
/// <c>CLAUDE_CODE_NO_FLICKER</c> is Claude Code's documented per-session switch: <c>1</c> is
/// fullscreen, <c>0</c> classic, and either outranks the saved <c>tui</c> setting and the automatic
/// choices for that process only (https://code.claude.com/docs/en/fullscreen). Nothing is written to
/// <c>~/.claude</c>. The choice is <c>fullscreen</c> (the default), <c>classic</c>, or <c>off</c> to
/// leave Claude Code to its own settings, and it is read, first match wins:
/// a renderer variable already in the terminal's environment, or one the session set or unset (the
/// user's own choice, left alone); <c>BEAGLE_CLAUDE_TUI</c> inherited by the daemon or set on the
/// session; the window's setting (Settings &gt; Shell, sent on <c>sm.connect</c> as
/// <c>claudeTui</c>); then the default.
/// </para>
/// <para>
/// Claude Code's "Try the new fullscreen renderer?" dialog is offered only to a session that STARTED
/// on the classic renderer with no saved <c>tui</c> setting, so a terminal started fullscreen never
/// sees it. There is no variable that suppresses it (no <c>CLAUDE_CODE_TUI_ASKED</c>; the count lives
/// in <c>~/.claude.json</c> as <c>fullscreenUpsellSeenCount</c> and stops after three launches or a
/// "Not now"), and this writes no one's config, so a user who picks classic may still be offered it.
/// </para>
/// </summary>
internal static class ClaudeRendererEnvironment
{
    public const string SettingVar = "BEAGLE_CLAUDE_TUI";
    public const string NoFlickerVar = "CLAUDE_CODE_NO_FLICKER";
    public const string DisableAltScreenVar = "CLAUDE_CODE_DISABLE_ALTERNATE_SCREEN";

    /// <param name="windowSetting">The window's setting for this session (<c>claudeTui</c>), or null.</param>
    public static void Apply(Dictionary<string, string> env, IReadOnlyDictionary<string, string?>? overlay,
        string? windowSetting = null)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool Named(string key, string var) => string.Equals(key, var, comparison);

        // The user's own choice, in the environment or on the session (a tombstone counts: they unset it).
        if (env.Keys.Any(k => Named(k, NoFlickerVar) || Named(k, DisableAltScreenVar))) return;
        if (overlay is not null && overlay.Keys.Any(k => Named(k, NoFlickerVar) || Named(k, DisableAltScreenVar))) return;

        var settingKey = env.Keys.FirstOrDefault(k => Named(k, SettingVar));
        var setting = (settingKey is not null ? env[settingKey] : windowSetting ?? "").Trim().ToLowerInvariant();
        var value = setting switch
        {
            "" or "fullscreen" => "1",
            "classic" or "default" => "0",
            _ => null, // off, or anything unrecognised: Claude Code decides.
        };
        if (value is not null) env[NoFlickerVar] = value;
    }
}
