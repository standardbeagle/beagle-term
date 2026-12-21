using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.Core.PowerShell;

/// <summary>
/// The one owner of what the hosted PowerShell SDK writes to the system log. It decides the
/// <c>powershell.config.json</c> beside the SDK (PowerShell reads its logging settings from that file, in the directory
/// System.Management.Automation.dll was loaded from: <see cref="SdkDirectory"/>) and is applied at startup, before any SDK call, by every
/// process that hosts PowerShell (the GUI, the daemon, a <c>--ps-host</c>).
/// <para>
/// Why: on Linux and macOS PowerShell logs to syslog, and with no setting it logs every script block it judges suspicious
/// (Add-Type, Marshal, reflection) at Warning, the text of the block included. A terminal runs the user's commands, so
/// that put the user's commands into the system journal (2.4 GB a day on a CI runner from the test host alone,
/// 2026-12-21). The rule:
/// </para>
/// <list type="bullet">
/// <item>Windows: nothing is written. PowerShell's logging settings in the file are Unix-only, and Group Policy
/// (ScriptBlockLogging under HKLM\Software\Policies) takes precedence over the file there anyway, so an admin's policy is
/// honoured as it always was and the default (event tracing nobody collects) stays.</item>
/// <item>Linux and macOS, an admin has configured logging for the machine's pwsh (<c>LogLevel</c> or
/// <c>PowerShellPolicies.ScriptBlockLogging</c> in the system <c>powershell.config.json</c> of a pwsh installed on it):
/// those two settings are copied, so the SDK logs as the admin asked. The SDK never read that file before: it reads only
/// its own directory's.</item>
/// <item>Linux and macOS, no such setting: <c>LogLevel</c> Error, which stops the suspicious-block entries.</item>
/// </list>
/// A file in the app directory that sets logging and was not written here is an admin's own: it is left alone.
/// Script-block logging is a security-audit channel, so this never overrides a choice someone made; it only replaces
/// PowerShell's default.
/// </summary>
public static class PowerShellLogging
{
    public const string ConfigFileName = "powershell.config.json";

    /// <summary>Marks the file's logging settings as written here, and says why (read by nothing but people).</summary>
    public const string ManagedKey = "BeagleTerm.Logging";

    const string Policies = "PowerShellPolicies";
    const string ScriptBlockLogging = "ScriptBlockLogging";
    const string LogLevel = "LogLevel";

    static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    /// <summary>Applies the rule to the SDK's directory, before any PowerShell SDK call. Returns what it did, for the log.</summary>
    public static string ApplyForThisProcess() =>
        Apply(SdkDirectory(), OperatingSystem.IsWindows(), OperatingSystem.IsWindows() ? [] : AdminConfigCandidates());

    /// <summary>Where PowerShell looks for its system config: the directory System.Management.Automation.dll was loaded
    /// from, else the app directory (PowerShell's own Utils.GetApplicationBase). That is the app directory in a published,
    /// RID-specific build, but <c>runtimes/unix/lib/&lt;tfm&gt;/</c> in a portable one (the dev backend, the test host):
    /// a file in the app directory there is never read. Naming the type loads the assembly; it runs none of its code.</summary>
    public static string SdkDirectory() =>
        Path.GetDirectoryName(typeof(System.Management.Automation.PSObject).Assembly.Location) is { Length: > 0 } dir
            ? dir
            : AppContext.BaseDirectory;

    /// <summary>The rule, applied to <paramref name="appBase"/>. Never throws: a directory it cannot write is reported.</summary>
    public static string Apply(string appBase, bool isWindows, IEnumerable<string> adminConfigs)
    {
        if (isWindows)
            return "Windows: PowerShell logging left to Group Policy";
        var path = Path.Combine(appBase, ConfigFileName);
        try
        {
            var own = Path.GetFullPath(path);
            var admin = AdminSettings(adminConfigs.Where(p => !string.Equals(Path.GetFullPath(p), own, StringComparison.Ordinal)));
            string? existing = File.Exists(path) ? File.ReadAllText(path) : null;
            var (content, why) = Decide(existing, admin);
            if (content is null || content == existing)
                return why;
            var tmp = $"{path}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, content);
            File.Move(tmp, path, overwrite: true);
            return why;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"could not write {path} ({ex.GetType().Name}): PowerShell logs with its defaults";
        }
    }

    /// <summary>The logging an admin configured for the machine's pwsh: the first of <paramref name="configFiles"/> that sets
    /// <c>LogLevel</c> or <c>PowerShellPolicies.ScriptBlockLogging</c>, as those two settings and the file they came from;
    /// null when none does. A file that does not read counts as not configured.</summary>
    public static (JsonObject Settings, string From)? AdminSettings(IEnumerable<string> configFiles)
    {
        foreach (var file in configFiles)
        {
            JsonObject? o;
            try { o = File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file), documentOptions: ReadOptions) as JsonObject : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { continue; }
            if (o is null)
                continue;
            var settings = new JsonObject();
            if (o[LogLevel] is JsonValue level)
                settings[LogLevel] = level.DeepClone();
            if ((o[Policies] as JsonObject)?[ScriptBlockLogging] is JsonObject sbl)
                settings[Policies] = new JsonObject { [ScriptBlockLogging] = sbl.DeepClone() };
            if (settings.Count > 0)
                return (settings, file);
        }
        return null;
    }

    /// <summary>The file's new content (null: leave it as it is) and what was decided. Keys other than the logging ones are kept.</summary>
    public static (string? Content, string Why) Decide(string? existing, (JsonObject Settings, string From)? admin)
    {
        JsonObject file;
        if (existing is null)
            file = new JsonObject();
        else
        {
            try { file = JsonNode.Parse(existing, documentOptions: ReadOptions) as JsonObject ?? throw new JsonException("not an object"); }
            catch (JsonException) { return (null, $"{ConfigFileName} beside the app does not read as JSON: left alone"); }
            if (file[ManagedKey] is null && (file[LogLevel] is not null || (file[Policies] as JsonObject)?[ScriptBlockLogging] is not null))
                return (null, $"{ConfigFileName} beside the app sets logging itself: left alone");
        }

        // every key this owns is removed and added back in one order, so an unchanged decision gives the same text
        file.Remove(LogLevel);
        file.Remove(ManagedKey);
        if (file[Policies] is JsonObject policies)
        {
            policies.Remove(ScriptBlockLogging);
            if (policies.Count == 0)
                file.Remove(Policies);
        }
        string why;
        if (admin is { } a)
        {
            foreach (var (key, value) in a.Settings)
            {
                if (key == Policies)
                {
                    var target = file[Policies] as JsonObject ?? new JsonObject();
                    target[ScriptBlockLogging] = value![ScriptBlockLogging]!.DeepClone();
                    file[Policies] = target;
                }
                else
                    file[key] = value!.DeepClone();
            }
            why = $"PowerShell logging as configured in {a.From}";
        }
        else
        {
            file[LogLevel] = "Error";
            why = "PowerShell logging quiet (LogLevel Error): no logging configured for this machine's pwsh";
        }
        file[ManagedKey] = why;
        return (file.ToJsonString(WriteOptions) + "\n", why);
    }

    /// <summary>The system <c>powershell.config.json</c> of each pwsh installed here: the one on PATH (its link resolved) first,
    /// then the standard install directories (Linux <c>/opt/microsoft/powershell/*</c>, macOS <c>/usr/local/microsoft/powershell/*</c>).</summary>
    public static IReadOnlyList<string> AdminConfigCandidates()
    {
        var dirs = new List<string>();
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var exe = Path.Combine(dir, "pwsh");
                if (!File.Exists(exe))
                    continue;
                var target = File.ResolveLinkTarget(exe, returnFinalTarget: true)?.FullName ?? exe;
                if (Path.GetDirectoryName(target) is { } d)
                    dirs.Add(d);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        foreach (var root in new[] { "/opt/microsoft/powershell", "/usr/local/microsoft/powershell" })
        {
            try
            {
                if (Directory.Exists(root))
                    dirs.AddRange(Directory.GetDirectories(root).Order(StringComparer.Ordinal));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return dirs.Distinct(StringComparer.Ordinal).Select(d => Path.Combine(d, ConfigFileName)).ToList();
    }
}
