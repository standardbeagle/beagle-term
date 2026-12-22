using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.App.Handlers;

internal sealed class BackgroundExecutionHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly BackgroundProcessManager _backgroundManager;
    private readonly SessionContextManager _sessionContextManager;
    private readonly JsonSerializerOptions _jsonOptions;

    public BackgroundExecutionHandler(
        MessageSender sender,
        BackgroundProcessManager backgroundManager,
        SessionContextManager sessionContextManager,
        JsonSerializerOptions jsonOptions)
    {
        _sender = sender;
        _backgroundManager = backgroundManager;
        _sessionContextManager = sessionContextManager;
        _jsonOptions = jsonOptions;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("backgroundExecution", p => { HandleBackgroundExecution(p); return Task.CompletedTask; });
        register("listBackgroundProcesses", _ => { HandleListBackgroundProcesses(); return Task.CompletedTask; });
        register("getBackgroundOutput", p => { HandleGetBackgroundOutput(p); return Task.CompletedTask; });
        register("killBackgroundProcess", p => { HandleKillBackgroundProcess(p); return Task.CompletedTask; });
        register("background:markSeen", p => { HandleMarkSeen(p); return Task.CompletedTask; });
        register("removeBackgroundProcess", p => { HandleRemoveBackgroundProcess(p); return Task.CompletedTask; });
    }

    private void HandleBackgroundExecution(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var executionId = payload.GetProperty("executionId").GetString()!;
        var command = payload.GetProperty("command").GetString()!;
        var sessionId = ids.SessionId;

        ISessionContext context;
        try
        {
            // Null means the local session; an unknown id is answered as an error rather than
            // silently backgrounding the command in a different session.
            context = _sessionContextManager.GetContextForSession(sessionId);
        }
        catch (UnknownSessionException ex)
        {
            DiagnosticLog.Log($"[BackgroundExecutionHandler] backgroundExecution: {ex.Message}");
            _sender.ReplyError("backgroundExecution", ids, ErrorSanitizer.ForClient(ex));
            return;
        }
        catch (InvalidOperationException ex)
        {
            // Null id, and the local session is not registered yet (startup race, not a fault).
            DiagnosticLog.Log($"[BackgroundExecutionHandler] backgroundExecution: local session not available: {ex.Message}");
            _sender.ReplyError("backgroundExecution", ids, HandlerErrors.NoLocalSessionYet);
            return;
        }

        var process = _backgroundManager.Create(executionId, command, context.Id);

        if (payload.TryGetProperty("existingOutputs", out var outputsElement) && outputsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var outputElem in outputsElement.EnumerateArray())
            {
                var outputType = outputElem.GetProperty("type").GetString();
                switch (outputType)
                {
                    case "text":
                        var blockElem = outputElem.GetProperty("block");
                        var streamProp = blockElem.GetProperty("stream");
                        var stream = streamProp.ValueKind == JsonValueKind.Number
                            ? (OutputStream)streamProp.GetInt32()
                            : ParseOutputStream(streamProp.GetString() ?? "stdout");
                        var timestampStr = blockElem.TryGetProperty("timestamp", out var ts)
                            ? ts.GetString()
                            : null;
                        var timestamp = !string.IsNullOrEmpty(timestampStr) && DateTime.TryParse(timestampStr, out var dt)
                            ? dt
                            : DateTime.UtcNow;

                        var block = new OutputBlock
                        {
                            Content = blockElem.GetProperty("content").GetString() ?? "",
                            Stream = stream,
                            Timestamp = timestamp
                        };
                        process.AddOutput(new TextOutput(block));
                        break;

                    case "object":
                        var dataElem = outputElem.GetProperty("data");
                        var data = JsonSerializer.Deserialize<ObjectData>(dataElem.GetRawText(), _jsonOptions);
                        if (data != null)
                        {
                            process.AddOutput(new ObjectOutput(data));
                        }
                        break;

                    case "error":
                        var message = outputElem.GetProperty("message").GetString() ?? "";
                        process.AddOutput(new ErrorOutput(message));
                        break;
                }
            }
        }

        _sender.Send("background:created", new
        {
            processId = process.Id,
            executionId,
            command,
            sessionId
        });

        _sender.Send("terminal:backgrounded", new { executionId, processId = process.Id });
    }

    private void HandleListBackgroundProcesses()
    {
        var processes = _backgroundManager.List().Select(p => new
        {
            id = p.Id,
            executionId = p.ExecutionId,
            command = p.Command,
            sessionId = p.SessionId,
            startTime = p.StartTime,
            endTime = p.EndTime,
            exitCode = p.ExitCode,
            isRunning = p.IsRunning,
            wasCancelled = p.WasCancelled,
            outcome = p.Outcome?.Wire(),
            seen = p.Seen,
            outputCount = p.OutputCount,
            droppedOutputCount = p.DroppedOutputCount
        });

        _sender.Send("background:list", new { processes });
    }

    private void HandleGetBackgroundOutput(JsonElement payload)
    {
        var processId = payload.GetProperty("processId").GetString()!;
        var process = _backgroundManager.Get(processId);

        if (process == null)
        {
            _sender.ReplyError("getBackgroundOutput", RequestIds.From(payload), $"Background process not found: {processId}");
            return;
        }

        var outputs = process.GetOutputs().Select(ConvertTerminalOutput);

        _sender.Send("background:output", new
        {
            processId,
            command = process.Command,
            isRunning = process.IsRunning,
            exitCode = process.ExitCode,
            outputs,
            // Non-zero => `outputs` is the retained tail, not the whole run.
            droppedOutputCount = process.DroppedOutputCount
        });
    }

    private void HandleKillBackgroundProcess(JsonElement payload)
    {
        var processId = payload.GetProperty("processId").GetString()!;
        var process = _backgroundManager.Get(processId);

        if (process == null)
        {
            _sender.ReplyError("killBackgroundProcess", RequestIds.From(payload), $"Background process not found: {processId}");
            return;
        }

        var context = _sessionContextManager.TryGetContext(process.SessionId);
        if (context != null)
        {
            context.Cancel(process.ExecutionId);
        }
        else
        {
            _backgroundManager.Complete(processId, -1, cancelled: true);
        }

        _sender.Send("background:killed", new { processId });
    }

    private void HandleMarkSeen(JsonElement payload)
    {
        var processId = payload.GetProperty("processId").GetString()!;
        if (_backgroundManager.Get(processId) is not { } process)
        {
            _sender.ReplyError("background:markSeen", RequestIds.From(payload), $"Background process not found: {processId}");
            return;
        }

        process.MarkSeen();
        if (process.Seen) _sender.Send("background:seen", new { processId });
    }

    private void HandleRemoveBackgroundProcess(JsonElement payload)
    {
        var processId = payload.GetProperty("processId").GetString()!;

        // Removing the record is all. The process's SessionId is the TAB's session — background
        // execution runs in the session it was started from. Removing used to unregister that
        // session and close its GUI companion: a leftover of the original design, where
        // backgrounding swapped the tab onto a fresh session and the old one went with the record.
        // With no swap, it cut the live tab off from its bridge (every later environment,
        // history or file request for it was "not registered").
        var removed = _backgroundManager.Remove(processId);

        _sender.Send("background:removed", new { processId, success = removed });
    }

    internal static object ConvertTerminalOutput(TerminalOutput output) => output switch
    {
        TextOutput t   => new { type = "text",    block   = t.Block },
        ObjectOutput o => new { type = "object",  data    = o.Data },
        ErrorOutput e  => new { type = "error",   message = e.Message },
        WidgetOutput w => new { type = "widget",  widget  = new { kind = w.Data.Kind, data = w.Data.Data } },
        _              => new { type = "unknown" }
    };

    private static OutputStream ParseOutputStream(string stream)
    {
        return stream.ToLowerInvariant() switch
        {
            "stdout" => OutputStream.Stdout,
            "stderr" => OutputStream.Stderr,
            "warning" => OutputStream.Warning,
            "verbose" => OutputStream.Verbose,
            "debug" => OutputStream.Debug,
            "information" => OutputStream.Information,
            _ => OutputStream.Stdout
        };
    }
}
