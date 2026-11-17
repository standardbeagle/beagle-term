using System.Text.RegularExpressions;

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
/// </remarks>
public static class BuiltInWatchRules
{
    public static void Register(WatchRuleEngine engine)
    {
        engine.AddRule(DevServerRule());
        engine.AddRule(ViteHmrRule());
        engine.AddRule(BuildErrorRule());
        engine.AddRule(TestResultRule());
        engine.AddRule(TestFailureRule());
        engine.AddRule(TypeScriptErrorRule());
        engine.AddRule(DotnetBuildSuccessRule());
        engine.AddRule(DotnetBuildErrorRule());
        engine.AddRule(CargoBuildErrorRule());
        engine.AddRule(CargoTestResultRule());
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

    private static WatchRule BuildErrorRule() => new()
    {
        Id = "builtin:build-error",
        Name = "Build Error",
        IsBuiltIn = true,
        Patterns =
        [
            new WatchPattern
            {
                Regex = @"(?:error|ERROR)\s*[:\[]?\s*(?<msg>.+)",
                Severity = NotificationSeverity.Error,
                TitleTemplate = "Build Error",
                MessageTemplate = "{msg}",
                PayloadParser = m => new CompilationErrorPayload(null, null, null, null, m.Groups["msg"].Value)
            }
        ]
    };

    private static WatchRule TestResultRule() => new()
    {
        Id = "builtin:test-result",
        Name = "Test Results",
        IsBuiltIn = true,
        Patterns =
        [
            new WatchPattern
            {
                Regex = @"Tests?\s+(?<passed>\d+)\s+passed.*?(?<failed>\d+)\s+failed",
                Severity = NotificationSeverity.Success, // Overridden by PayloadParser logic
                TitleTemplate = "Test Results",
                MessageTemplate = "{passed} passed, {failed} failed",
                AutoDismissAfter = TimeSpan.FromSeconds(10),
                PayloadParser = m =>
                {
                    int.TryParse(m.Groups["passed"].Value, out var passed);
                    int.TryParse(m.Groups["failed"].Value, out var failed);
                    return new TestResultPayload(passed, failed);
                }
            }
        ]
    };

    private static WatchRule TestFailureRule() => new()
    {
        Id = "builtin:test-failure",
        Name = "Test Failure",
        IsBuiltIn = true,
        Patterns =
        [
            new WatchPattern
            {
                Regex = @"FAIL\s+(?<file>\S+)",
                Severity = NotificationSeverity.Error,
                TitleTemplate = "Test Failed",
                MessageTemplate = "Failed: {file}",
                PayloadParser = m => new TestResultPayload(0, 1, File: m.Groups["file"].Value)
            }
        ]
    };

    private static WatchRule TypeScriptErrorRule() => new()
    {
        Id = "builtin:tsc-error",
        Name = "TypeScript Error",
        ToolMatcher = "tsc",
        IsBuiltIn = true,
        Patterns =
        [
            new WatchPattern
            {
                Regex = @"(?<file>[^(]+)\((?<line>\d+),(?<col>\d+)\):\s*error\s+(?<code>TS\d+):\s*(?<msg>.+)",
                Severity = NotificationSeverity.Error,
                TitleTemplate = "TypeScript Error {code}",
                MessageTemplate = "{file}:{line} — {msg}",
                PayloadParser = m =>
                {
                    int.TryParse(m.Groups["line"].Value, out var line);
                    int.TryParse(m.Groups["col"].Value, out var col);
                    return new CompilationErrorPayload(
                        m.Groups["file"].Value, line, col,
                        m.Groups["code"].Value, m.Groups["msg"].Value);
                }
            }
        ]
    };

    private static WatchRule DotnetBuildSuccessRule() => new()
    {
        Id = "builtin:dotnet-build-success",
        Name = ".NET Build Success",
        ToolMatcher = "dotnet",
        IsBuiltIn = true,
        Patterns =
        [
            new WatchPattern
            {
                Regex = @"Build succeeded",
                Severity = NotificationSeverity.Success,
                TitleTemplate = "Build Succeeded",
                MessageTemplate = ".NET build completed successfully",
                AutoDismissAfter = TimeSpan.FromSeconds(5),
                PayloadParser = _ => new BuildResultPayload(true, "dotnet")
            }
        ]
    };

    private static WatchRule DotnetBuildErrorRule() => new()
    {
        Id = "builtin:dotnet-build-error",
        Name = ".NET Build Error",
        ToolMatcher = "dotnet",
        IsBuiltIn = true,
        Patterns =
        [
            new WatchPattern
            {
                Regex = @"error (?<code>\w+): (?<msg>.+)",
                Severity = NotificationSeverity.Error,
                TitleTemplate = "Build Error {code}",
                MessageTemplate = "{msg}",
                PayloadParser = m => new CompilationErrorPayload(null, null, null, m.Groups["code"].Value, m.Groups["msg"].Value)
            }
        ]
    };

    private static WatchRule CargoBuildErrorRule() => new()
    {
        Id = "builtin:cargo-error",
        Name = "Cargo Compile Error",
        ToolMatcher = "cargo",
        IsBuiltIn = true,
        Patterns =
        [
            new WatchPattern
            {
                Regex = @"error\[(?<code>E\d+)\]: (?<msg>.+)",
                Severity = NotificationSeverity.Error,
                TitleTemplate = "Compile Error {code}",
                MessageTemplate = "{msg}",
                PayloadParser = m => new CompilationErrorPayload(null, null, null, m.Groups["code"].Value, m.Groups["msg"].Value)
            }
        ]
    };

    private static WatchRule CargoTestResultRule() => new()
    {
        Id = "builtin:cargo-test",
        Name = "Cargo Test Results",
        ToolMatcher = "cargo",
        IsBuiltIn = true,
        Patterns =
        [
            new WatchPattern
            {
                Regex = @"test result:.*?(?<passed>\d+) passed; (?<failed>\d+) failed",
                Severity = NotificationSeverity.Success,
                TitleTemplate = "Test Results",
                MessageTemplate = "{passed} passed, {failed} failed",
                AutoDismissAfter = TimeSpan.FromSeconds(10),
                PayloadParser = m =>
                {
                    int.TryParse(m.Groups["passed"].Value, out var passed);
                    int.TryParse(m.Groups["failed"].Value, out var failed);
                    return new TestResultPayload(passed, failed);
                }
            }
        ]
    };
}
