namespace BeagleTerm.Notifications;

/// <summary>
/// Registers built-in watch rules for common dev tools.
/// </summary>
/// <remarks>
/// No rule here decides that a process is waiting on the user. That is the daemon's call
/// (<c>ActivityClassifier</c>, published as <c>process.activity</c>), made from the terminal's screen and
/// cursor — not from a line of output that contains "y/n". The <c>builtin:stdin-prompt</c> rule that did
/// it from raw output, with <see cref="NotificationDemand.Blocked"/>, was removed: a second owner of the
/// same question, wrong whenever a program printed the words without asking anything.
/// <para>
/// Nor does any rule here recognise a build, a test run or a compiler error. Those are the daemon's
/// (<c>SessionServer/Checks</c>, docs/features/checks.md): it sees every byte a terminal writes, whether
/// or not a window is attached, where these rules saw only what reached this GUI — and they matched any
/// line containing "error" in any program. The page raises a failed check's notification from the
/// daemon's <c>check.changed</c>.
/// </para>
/// </remarks>
public static class BuiltInWatchRules
{
    public static void Register(WatchRuleEngine engine)
    {
        engine.AddRule(DevServerRule());
        engine.AddRule(ViteHmrRule());
    }

    private static WatchRule DevServerRule() => new()
    {
        Id = "builtin:dev-server",
        Name = "Dev Server Ready",
        IsBuiltIn = true,
        Patterns =
        [
            new WatchPattern
            {
                Regex = @"Local:\s+(?<url>https?://\S+)",
                Severity = NotificationSeverity.Success,
                TitleTemplate = "Server Ready",
                MessageTemplate = "Dev server running at {url}",
                AutoDismissAfter = TimeSpan.FromSeconds(10),
                PayloadParser = m =>
                {
                    var url = m.Groups["url"].Value;
                    int? port = null;
                    if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                        port = uri.Port;
                    return new ServerReadyPayload(url, port);
                }
            }
        ]
    };

    private static WatchRule ViteHmrRule() => new()
    {
        Id = "builtin:vite-hmr",
        Name = "Vite HMR Update",
        ToolMatcher = "vite",
        IsBuiltIn = true,
        Patterns =
        [
            new WatchPattern
            {
                Regex = @"hmr update (?<file>\S+)",
                Severity = NotificationSeverity.Info,
                TitleTemplate = "HMR Update",
                MessageTemplate = "Hot module replacement: {file}",
                AutoDismissAfter = TimeSpan.FromSeconds(3),
                // Ambient: this fires every time a file is saved. It is the dev server working,
                // not an event anyone needs told about, and as a toast it was pure churn — it
                // took over the screen during exactly the editing loop it was reporting on.
                Demand = NotificationDemand.Ambient
            }
        ]
    };
}
