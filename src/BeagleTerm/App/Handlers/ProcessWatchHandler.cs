using System.Text.Json;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App.Handlers;

internal sealed class ProcessWatchHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly ProcessWatcher _processWatcher;

    public ProcessWatchHandler(MessageSender sender, ProcessWatcher processWatcher)
    {
        _sender = sender;
        _processWatcher = processWatcher;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("process:watch", p => { HandleProcessWatch(p); return Task.CompletedTask; });
        register("process:unwatch", p => { HandleProcessUnwatch(p); return Task.CompletedTask; });
        register("process:unwatchAll", _ => { HandleProcessUnwatchAll(); return Task.CompletedTask; });
        register("process:viewDetails", p => { HandleProcessViewDetails(p); return Task.CompletedTask; });
    }

    private void HandleProcessWatch(JsonElement payload)
    {
        if (payload.TryGetProperty("pids", out var pidsElement) && pidsElement.ValueKind == JsonValueKind.Array)
        {
            var pids = pidsElement.EnumerateArray()
                .Where(p => p.ValueKind == JsonValueKind.Number)
                .Select(p => p.GetInt32())
                .ToList();

            _processWatcher.Watch(pids);
            _sender.Send("process:watching", new { pids, watchedCount = _processWatcher.WatchedCount });
        }
    }

    private void HandleProcessUnwatch(JsonElement payload)
    {
        if (payload.TryGetProperty("pids", out var pidsElement) && pidsElement.ValueKind == JsonValueKind.Array)
        {
            var pids = pidsElement.EnumerateArray()
                .Where(p => p.ValueKind == JsonValueKind.Number)
                .Select(p => p.GetInt32())
                .ToList();

            _processWatcher.Unwatch(pids);
            _sender.Send("process:unwatched", new { pids, watchedCount = _processWatcher.WatchedCount });
        }
    }

    private void HandleProcessUnwatchAll()
    {
        _processWatcher.UnwatchAll();
        _sender.Send("process:unwatchedAll", new { watchedCount = 0 });
    }

    private void HandleProcessViewDetails(JsonElement payload)
    {
        var pid = payload.GetProperty("pid").GetInt32();

        try
        {
            var process = System.Diagnostics.Process.GetProcessById(pid);
            var details = new
            {
                id = process.Id,
                name = process.ProcessName,
                startTime = process.StartTime.ToString("o"),
                totalProcessorTime = process.TotalProcessorTime.ToString(),
                workingSet64 = process.WorkingSet64,
                privateMemorySize64 = process.PrivateMemorySize64,
                threadCount = process.Threads.Count,
                handleCount = process.HandleCount,
                mainWindowTitle = process.MainWindowTitle,
                responding = process.Responding
            };

            _sender.Send("process:details", details);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProcessWatchHandler] HandleProcessViewDetails failed: {ex}");
            _sender.ReplyError("process:viewDetails", RequestIds.From(payload), $"Failed to get process details: {ErrorSanitizer.ForClient(ex)}");
        }
    }
}
