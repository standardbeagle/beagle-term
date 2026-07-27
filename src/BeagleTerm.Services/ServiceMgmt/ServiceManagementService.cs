using System.Globalization;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.PowerShell.ServiceMgmt;

/// <summary>
/// Provides systemd service listing, control, log retrieval, and configuration inspection.
/// All async methods accept CancellationToken and return error-safe results.
/// </summary>
public sealed class ServiceManagementService
{
    /// <summary>
    /// Lists systemd services with optional filtering and sorting.
    /// </summary>
    public async Task<ServiceEntry[]> GetServicesAsync(
        string? name = null,
        ServiceStatus? status = null,
        ServiceSortField sort = ServiceSortField.Name,
        bool descending = false,
        CancellationToken ct = default)
    {
        var (stdout, _, exitCode) = await ProcessRunner.RunAsync(
            "systemctl",
            "list-units --type=service --all --no-pager --plain",
            ct).ConfigureAwait(false);

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            return [];

        var entries = ParseServiceList(stdout);

        if (name is not null)
            entries = entries.Where(e =>
                e.Name.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                (e.DisplayName?.Contains(name, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();

        if (status.HasValue)
            entries = entries.Where(e => e.Status == status.Value).ToList();

        var sorted = SortEntries(entries, sort, descending);
        return sorted.ToArray();
    }

    /// <summary>
    /// Starts a systemd service. Returns true if the command succeeded.
    /// </summary>
    public async Task<bool> StartServiceAsync(
        string name,
        bool wait = true,
        int timeoutSeconds = 30,
        CancellationToken ct = default)
    {
        var args = wait
            ? $"start {name} --no-ask-password"
            : $"start {name} --no-block --no-ask-password";

        var (_, _, exitCode) = await ProcessRunner.RunAsync("systemctl", args, ct).ConfigureAwait(false);
        return exitCode == 0;
    }

    /// <summary>
    /// Stops a systemd service. When force is true, sends SIGKILL instead of SIGTERM.
    /// Returns true if the command succeeded.
    /// </summary>
    public async Task<bool> StopServiceAsync(
        string name,
        bool force = false,
        CancellationToken ct = default)
    {
        if (force)
        {
            var (_, _, exitCode) = await ProcessRunner.RunAsync(
                "systemctl", $"kill {name} --signal=SIGKILL --no-ask-password", ct).ConfigureAwait(false);
            return exitCode == 0;
        }
        else
        {
            var (_, _, exitCode) = await ProcessRunner.RunAsync(
                "systemctl", $"stop {name} --no-ask-password", ct).ConfigureAwait(false);
            return exitCode == 0;
        }
    }

    /// <summary>
    /// Restarts a systemd service. Returns true if the command succeeded.
    /// </summary>
    public async Task<bool> RestartServiceAsync(string name, CancellationToken ct = default)
    {
        var (_, _, exitCode) = await ProcessRunner.RunAsync(
            "systemctl", $"restart {name} --no-ask-password", ct).ConfigureAwait(false);
        return exitCode == 0;
    }

    /// <summary>
    /// Retrieves recent journal entries for a service with optional level and text filtering.
    /// </summary>
    public async Task<ServiceLogEntry[]> GetServiceLogsAsync(
        string name,
        int lines = 50,
        string? level = null,
        string? grep = null,
        CancellationToken ct = default)
    {
        var args = $"-u {name} -n {lines} --no-pager -o json";

        if (level is not null)
            args += $" -p {level}";

        if (grep is not null)
            args += $" --grep={grep}";

        var (stdout, _, exitCode) = await ProcessRunner.RunAsync("journalctl", args, ct).ConfigureAwait(false);

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            return [];

        return ParseJournalLines(stdout);
    }

    /// <summary>
    /// Returns all systemd properties for a service as key-value pairs.
    /// </summary>
    public async Task<Dictionary<string, string>> GetServiceConfigAsync(
        string name,
        CancellationToken ct = default)
    {
        var (stdout, _, exitCode) = await ProcessRunner.RunAsync(
            "systemctl", $"show {name} --no-pager", ct).ConfigureAwait(false);

        var config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            return config;

        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var eqIdx = line.IndexOf('=');
            if (eqIdx <= 0)
                continue;

            var key = line[..eqIdx];
            var value = line[(eqIdx + 1)..];
            config[key] = value;
        }

        return config;
    }


    private static List<ServiceEntry> ParseServiceList(string output)
    {
        var entries = new List<ServiceEntry>();
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        foreach (var line in lines)
        {
            // systemctl --plain output: UNIT LOAD ACTIVE SUB DESCRIPTION...
            // Empty lines and the summary line at the end ("N loaded units listed") are skipped
            var parts = line.Split(' ', 5, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
                continue;

            var unit = parts[0];
            var load = parts[1];
            var active = parts[2];
            var sub = parts[3];
            var description = parts.Length > 4 ? parts[4] : null;

            // Skip non-service units and the summary footer
            if (!unit.EndsWith(".service", StringComparison.Ordinal))
                continue;

            // Skip the "not-found" units that systemctl sometimes lists
            if (string.Equals(load, "not-found", StringComparison.OrdinalIgnoreCase))
                continue;

            var serviceName = unit[..^".service".Length];

            entries.Add(new ServiceEntry
            {
                Name = serviceName,
                DisplayName = description,
                Status = MapActiveState(active, sub),
                StartType = ServiceStartType.Unknown, // Requires `systemctl show` for UnitFileState
                Target = ServiceTarget.Systemd,
            });
        }

        return entries;
    }

    private static ServiceStatus MapActiveState(string active, string sub)
    {
        // SUB state provides more specificity than ACTIVE
        if (string.Equals(sub, "running", StringComparison.OrdinalIgnoreCase))
            return ServiceStatus.Running;

        if (string.Equals(sub, "exited", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sub, "dead", StringComparison.OrdinalIgnoreCase))
            return ServiceStatus.Stopped;

        // Fall back to ACTIVE state
        return active.ToLowerInvariant() switch
        {
            "active" => ServiceStatus.Running,
            "inactive" => ServiceStatus.Stopped,
            "activating" => ServiceStatus.Starting,
            "deactivating" => ServiceStatus.Stopping,
            "failed" => ServiceStatus.Degraded,
            _ => ServiceStatus.Unknown,
        };
    }

    private static ServiceLogEntry[] ParseJournalLines(string output)
    {
        var entries = new List<ServiceLogEntry>();

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;

                var timestamp = DateTime.UnixEpoch;
                if (root.TryGetProperty("__REALTIME_TIMESTAMP", out var tsEl))
                {
                    var tsStr = tsEl.GetString();
                    if (tsStr is not null && long.TryParse(tsStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var usec))
                        timestamp = DateTime.UnixEpoch.AddTicks(usec * 10); // microseconds to ticks
                }

                var priority = "6"; // default to info
                if (root.TryGetProperty("PRIORITY", out var priEl))
                    priority = priEl.GetString() ?? "6";

                var message = "";
                if (root.TryGetProperty("MESSAGE", out var msgEl))
                    message = msgEl.GetString() ?? "";

                string? unit = null;
                if (root.TryGetProperty("_SYSTEMD_UNIT", out var unitEl))
                    unit = unitEl.GetString();

                entries.Add(new ServiceLogEntry
                {
                    Timestamp = timestamp,
                    Level = MapPriority(priority),
                    Message = message,
                    Unit = unit,
                });
            }
            catch (JsonException)
            {
                // Skip malformed JSON lines
            }
        }

        return entries.ToArray();
    }

    private static string MapPriority(string priority)
    {
        return priority switch
        {
            "0" or "1" or "2" => "Error",
            "3" => "Warning",
            "4" => "Notice",
            "5" => "Info",
            "6" or "7" => "Debug",
            _ => "Info",
        };
    }

    private static IEnumerable<ServiceEntry> SortEntries(List<ServiceEntry> entries, ServiceSortField sort, bool descending)
    {
        IOrderedEnumerable<ServiceEntry> ordered = sort switch
        {
            ServiceSortField.Name => entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            ServiceSortField.Status => entries.OrderBy(e => e.Status),
            ServiceSortField.StartType => entries.OrderBy(e => e.StartType),
            ServiceSortField.Memory => entries.OrderBy(e => e.MemoryBytes ?? 0),
            ServiceSortField.Cpu => entries.OrderBy(e => e.CpuPercent ?? 0),
            ServiceSortField.Uptime => entries.OrderBy(e => e.Uptime ?? TimeSpan.Zero),
            _ => entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
        };

        return descending ? ordered.Reverse() : ordered;
    }

}
