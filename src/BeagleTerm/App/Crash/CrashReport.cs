using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace BeagleTerm.App.Crash;

/// <summary>
/// One crash, written down completely: what the user was told, the full exception, the machine
/// and build it happened on, and the last lines of this run's diagnostic log. The file is what a
/// bug report attaches and what "Copy details" puts on the clipboard, so it must stand on its own.
///
/// <para>
/// Each crash gets its own file under <c>crash-reports/</c> (the newest <see cref="Retained"/>
/// are kept), and <c>crash.log</c> beside it always holds the latest, at the path older builds
/// and older instructions name.
/// </para>
/// </summary>
internal sealed class CrashReport
{
    /// <summary>How many crash reports to keep. Each is a few KB; this is about clutter, not size.</summary>
    internal const int Retained = 20;

    /// <summary>Lines of the diagnostic log quoted at the end of a report.</summary>
    internal const int LogTailLines = 60;

    public required Exception Exception { get; init; }
    public required CrashExplanation Explanation { get; init; }
    public required bool Running { get; init; }
    public DateTimeOffset At { get; init; } = DateTimeOffset.Now;
    public string? DiagnosticLogPath { get; init; }

    /// <summary>Where crash files live: <c>%LOCALAPPDATA%\beagle-term</c> (and its XDG equivalent).</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "beagle-term");

    /// <summary>The report as text — the file's contents and the clipboard's.</summary>
    public string Render()
    {
        var sb = new StringBuilder();
        sb.AppendLine("BeagleTerm crash report");
        sb.AppendLine(new string('=', 23));
        sb.AppendLine();
        sb.AppendLine($"What happened: {Explanation.Headline}");
        sb.AppendLine(Explanation.Explanation);
        if (Explanation.Remedy is { } remedy) sb.AppendLine($"What to do:    {remedy}");
        sb.AppendLine();
        sb.AppendLine($"When:          {At:yyyy-MM-dd HH:mm:ss zzz} ({At.UtcDateTime:O})");
        sb.AppendLine($"Phase:         {(Running ? "running (the window was open)" : "startup (the window never opened)")}");
        sb.AppendLine($"Version:       {AppVersion()}");
        sb.AppendLine($"Executable:    {Environment.ProcessPath}");
        sb.AppendLine($"Process:       {Environment.ProcessId}, up {Uptime()}");
        sb.AppendLine($"OS:            {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"Runtime:       {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.ProcessArchitecture})");
        var instance = Environment.GetEnvironmentVariable("BEAGLETERM_INSTANCE");
        sb.AppendLine($"Instance:      {(string.IsNullOrEmpty(instance) ? "default" : instance)}");
        if (DiagnosticLogPath is not null)
            sb.AppendLine($"Diagnostic log: {DiagnosticLogPath}");
        sb.AppendLine();
        sb.AppendLine("Exception");
        sb.AppendLine("---------");
        sb.AppendLine(Exception.ToString());

        var tail = LogTail(DiagnosticLogPath, LogTailLines);
        if (tail.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Last {tail.Count} lines of the diagnostic log");
            sb.AppendLine(new string('-', 40));
            foreach (var line in tail) sb.AppendLine(line);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Writes the report and returns its path; null when nothing could be written (the dialog still
    /// shows, it just has no file to point at). Never throws — this runs inside the crash handler.
    /// </summary>
    public string? Write(string? directory = null)
    {
        try
        {
            var dir = directory ?? DefaultDirectory;
            var reports = Path.Combine(dir, "crash-reports");
            Directory.CreateDirectory(reports);
            var text = Render();
            var path = Path.Combine(reports, $"crash-{At:yyyyMMdd-HHmmss}-{Environment.ProcessId}.txt");
            File.WriteAllText(path, text);
            try { File.WriteAllText(Path.Combine(dir, "crash.log"), text); } catch { /* the dated copy stands */ }
            Prune(reports);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static void Prune(string reports)
    {
        try
        {
            foreach (var stale in new DirectoryInfo(reports).GetFiles("crash-*.txt")
                         .OrderByDescending(f => f.LastWriteTimeUtc).Skip(Retained))
            {
                try { stale.Delete(); } catch { /* in use, or gone */ }
            }
        }
        catch { /* housekeeping */ }
    }

    internal static string AppVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(CrashReport).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
    }

    private static string Uptime()
    {
        try
        {
            var up = DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime;
            return up.TotalMinutes >= 1 ? $"{(int)up.TotalMinutes}m {up.Seconds}s" : $"{up.TotalSeconds:F1}s";
        }
        catch
        {
            return "unknown";
        }
    }

    /// <summary>The last <paramref name="count"/> lines of a file another writer may still hold open.</summary>
    internal static IReadOnlyList<string> LogTail(string? path, int count)
    {
        if (path is null) return [];
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = new Queue<string>(count);
            while (reader.ReadLine() is { } line)
            {
                if (lines.Count == count) lines.Dequeue();
                lines.Enqueue(line);
            }
            return [.. lines];
        }
        catch
        {
            return [];
        }
    }
}
