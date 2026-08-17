using System.Text.Json;
using BeagleTerm.PowerShell;

using BeagleTerm.Sessions;

namespace BeagleTerm.App.Handlers;

internal sealed class FileMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionManager _sessionManager;
    private readonly SessionContextManager _sessionContextManager;
    private readonly Func<string?, ISessionContext> _contextResolver;

    public FileMessageHandler(MessageSender sender, SessionManager sessionManager,
        SessionContextManager sessionContextManager)
    {
        _sender = sender;
        _sessionManager = sessionManager;
        _sessionContextManager = sessionContextManager;
        _contextResolver = GetContext;
    }

    /// <summary>
    /// Test-only constructor that accepts a custom context resolver.
    /// </summary>
    internal FileMessageHandler(
        MessageSender sender,
        SessionManager sessionManager,
        Func<string?, ISessionContext> contextResolver)
    {
        _sender = sender;
        _sessionManager = sessionManager;
        _sessionContextManager = null!;
        _contextResolver = contextResolver;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("file:openInExplorer", p => { HandleFileOpenInExplorer(p); return Task.CompletedTask; });
        register("file:open", p => { HandleFileOpen(p); return Task.CompletedTask; });
        register("file:openTerminal", p => { HandleFileOpenTerminal(p); return Task.CompletedTask; });
        register("file:read", HandleFileRead);
        register("file:write", HandleFileWrite);
    }

    private void HandleFileOpenInExplorer(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;
        var openParent = payload.TryGetProperty("openParent", out var openParentElement) && openParentElement.GetBoolean();

        try
        {
            string targetPath = path;
            string? selectArg = null;

            if (openParent || File.Exists(path))
            {
                targetPath = Path.GetDirectoryName(path) ?? path;
                if (File.Exists(path))
                {
                    selectArg = path;
                }
            }

            if (OperatingSystem.IsWindows())
            {
                if (selectArg != null)
                {
                    System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{selectArg}\"");
                }
                else
                {
                    System.Diagnostics.Process.Start("explorer.exe", $"\"{targetPath}\"");
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (selectArg != null)
                {
                    System.Diagnostics.Process.Start("open", $"-R \"{selectArg}\"");
                }
                else
                {
                    System.Diagnostics.Process.Start("open", $"\"{targetPath}\"");
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                System.Diagnostics.Process.Start("xdg-open", $"\"{targetPath}\"");
            }

            _sender.Send("file:openInExplorer:result", new { path, success = true });
        }
        catch (Exception ex)
        {
            _sender.SendError($"Failed to open in explorer: {ex.Message}");
        }
    }

    private void HandleFileOpen(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;

        try
        {
            if (!File.Exists(path))
            {
                _sender.SendError($"File not found: {path}");
                return;
            }

            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            };
            System.Diagnostics.Process.Start(startInfo);

            _sender.Send("file:open:result", new { path, success = true });
        }
        catch (Exception ex)
        {
            _sender.SendError($"Failed to open file: {ex.Message}");
        }
    }

    private void HandleFileOpenTerminal(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;

        try
        {
            string targetPath = Directory.Exists(path) ? path : (Path.GetDirectoryName(path) ?? path);

            if (OperatingSystem.IsWindows())
            {
                var startInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "wt.exe",
                    Arguments = $"-d \"{targetPath}\"",
                    UseShellExecute = true
                };

                try
                {
                    System.Diagnostics.Process.Start(startInfo);
                }
                catch
                {
                    startInfo.FileName = "cmd.exe";
                    startInfo.Arguments = $"/K cd /d \"{targetPath}\"";
                    System.Diagnostics.Process.Start(startInfo);
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                System.Diagnostics.Process.Start("open", $"-a Terminal \"{targetPath}\"");
            }
            else if (OperatingSystem.IsLinux())
            {
                var terminals = new[] { "gnome-terminal", "konsole", "xfce4-terminal", "xterm" };
                foreach (var terminal in terminals)
                {
                    try
                    {
                        var startInfo = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = terminal,
                            Arguments = $"--working-directory=\"{targetPath}\"",
                            UseShellExecute = true
                        };
                        System.Diagnostics.Process.Start(startInfo);
                        break;
                    }
                    catch
                    {
                        continue;
                    }
                }
            }

            _sender.Send("file:openTerminal:result", new { path = targetPath, success = true });
        }
        catch (Exception ex)
        {
            _sender.SendError($"Failed to open terminal: {ex.Message}");
        }
    }

    private async Task HandleFileRead(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;
        var requestId = payload.TryGetProperty("requestId", out var reqIdElement)
            ? reqIdElement.GetString() ?? ""
            : "";
        var sessionId = payload.TryGetProperty("sessionId", out var sidEl) ? sidEl.GetString() : null;

        try
        {
            var context = _contextResolver(sessionId);
            var (content, isNew, error) = await context.ReadFileAsync(path, await ResolveCwdAsync(context, path));

            if (error != null)
                _sender.Send("file:read:result", new { requestId, error });
            else
                _sender.Send("file:read:result", new { requestId, content, isNew });
        }
        catch (Exception ex)
        {
            _sender.Send("file:read:result", new { requestId, error = ex.Message });
        }
    }

    private async Task HandleFileWrite(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;
        var content = payload.GetProperty("content").GetString() ?? "";
        var requestId = payload.TryGetProperty("requestId", out var reqIdElement)
            ? reqIdElement.GetString() ?? ""
            : "";
        var sessionId = payload.TryGetProperty("sessionId", out var sidEl) ? sidEl.GetString() : null;

        try
        {
            var context = _contextResolver(sessionId);
            var (success, resolvedPath, error) =
                await context.WriteFileAsync(path, await ResolveCwdAsync(context, path), content);

            if (error != null)
                _sender.Send("file:write:result", new { requestId, error });
            else
                _sender.Send("file:write:result", new { requestId, success, path = resolvedPath });
        }
        catch (Exception ex)
        {
            _sender.Send("file:write:result", new { requestId, error = ex.Message });
        }
    }

    /// <summary>
    /// Working directory a RELATIVE path should resolve against, asked of the session itself.
    ///
    /// <para>
    /// The client no longer sends one. It used to send its own copy, which is the GUI's cache of
    /// a value the session server owns — stale whenever a <c>cd</c> had not yet round-tripped, and
    /// meaningless on a remote host. The context knows its canonical
    /// <see cref="BridgeSessionContext.SessionManagerId"/>, so it can ask regardless of which
    /// id-space the caller addressed it by.
    /// </para>
    /// <para>
    /// An absolute path needs no cwd, so the round trip is skipped for one. "Absolute" is checked
    /// in BOTH dialects deliberately: this runs before we know the session's platform, and a path
    /// absolute under either convention cannot need a working directory. The rare path that is
    /// absolute in one and relative in the other costs an unnecessary lookup, never a wrong answer.
    /// </para>
    /// </summary>
    private static async Task<string?> ResolveCwdAsync(ISessionContext context, string path)
    {
        if (PathDialect.Posix().IsAbsolute(path) || PathDialect.Windows().IsAbsolute(path))
            return null;

        if (context is not BridgeSessionContext bridge)
            return null;

        var location = await bridge.GetSessionLocationAsync(bridge.SessionManagerId);
        return location?.AbsoluteCwd;
    }

    /// <summary>
    /// Get the session context for the given session ID, or the default local context.
    /// </summary>
    private ISessionContext GetContext(string? sessionId)
    {
        return _sessionContextManager.GetContextForSession(sessionId);
    }
}
