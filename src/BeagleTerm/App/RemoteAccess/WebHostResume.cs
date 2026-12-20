using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>
/// An in-app update (<c>UpdateService.Apply</c>) replaces the install directory, and the web host add-on runs
/// out of it: the updater ends it, and nothing used to start it again, so remote access silently went away
/// with every update. Before the swap the running host's arguments (web.json's <c>args</c>) are written to
/// <c>web.resume.json</c> beside web.json and the host is stopped through its own stop; the relaunched app
/// starts it again with the same arguments and deletes the record. The record is taken before the start, so
/// a host that cannot start is reported once, never retried at every launch.
/// </summary>
internal static class WebHostResume
{
    public const string FileName = "web.resume.json";

    public static string PathFor(PathSettings settings) =>
        Path.Combine(Path.GetDirectoryName(BeagleTermPaths.WebInfoPathFor(BeagleTermPaths.InstanceName, settings))!, FileName);

    /// <summary>
    /// Records the running host's arguments at <paramref name="resumePath"/> and stops it. Does nothing when no
    /// host is running. Never throws: an update must not be held back by the optional add-on.
    /// </summary>
    public static void RecordAndStop(WebHostControl host, string resumePath, TimeSpan grace, Action<string> log)
    {
        try
        {
            if (host.RunningArgs() is not { } args) return;
            Directory.CreateDirectory(Path.GetDirectoryName(resumePath)!);
            File.WriteAllText(resumePath, JsonSerializer.Serialize(new { args }));
            var pid = host.Stop(grace);
            log($"stopped the web host (pid {pid}) for the update; it starts again with the app");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log($"could not record the web host for the update: {ex.GetType().Name}");
        }
    }

    /// <summary>The recorded arguments, removing the record; null when there is none (or it is unreadable).</summary>
    public static IReadOnlyList<string>? Take(string resumePath)
    {
        if (!File.Exists(resumePath)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(resumePath));
            if (!doc.RootElement.TryGetProperty("args", out var a) || a.ValueKind != JsonValueKind.Array) return null;
            return a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            try { File.Delete(resumePath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Starts the host an update stopped, if one was recorded. Fire-and-forget from app start. True when there was one.
    /// </summary>
    public static bool ResumeInBackground(WebHostControl host, string resumePath, Action<string> log)
    {
        if (Take(resumePath) is not { } args) return false;
        StartInBackground(host, args, "after the update", log);
        return true;
    }

    /// <summary>Starts a host again with <paramref name="args"/>; <paramref name="why"/> ends the log line.</summary>
    internal static void StartInBackground(WebHostControl host, IReadOnlyList<string> args, string why, Action<string> log)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var (started, error) = await host.StartWithArgsAsync(args, CancellationToken.None).ConfigureAwait(false);
                log(started is { } s ? $"web host started again {why} (pid {s.Pid}, {s.Url})"
                    : $"the web host did not start again {why}: {error}");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                log($"the web host did not start again {why}: {ex.GetType().Name}");
            }
        });
    }
}
