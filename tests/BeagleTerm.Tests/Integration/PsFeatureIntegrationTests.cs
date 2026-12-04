using System.Text.Json;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests exercising PowerShell-specific features (ps.execute, ps.cancel,
/// ps.resolveEditor, ps.resolveCommand) through a real in-process SessionServer.
/// Validates object streaming, error reporting, CWD tracking, cancellation, and
/// command resolution via JSON-RPC notifications.
///
/// Uses <see cref="SharedSessionServerFixture"/> so the server starts once for the
/// entire collection rather than once per test class.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class PsFeatureIntegrationTests(SharedSessionServerFixture fixture)
{
    /// <summary>
    /// Collects notifications until ps.complete arrives, with a diagnostic timeout.
    /// Returns (objects, errors, completeParams).
    /// </summary>
    private async Task<(List<JsonElement> objects, List<string> errors, JsonElement complete)>
        ExecuteAndCollectAsync(string command, TimeSpan? timeout = null)
    {
        var (objects, errors, complete) = await fixture.ExecuteAndCollectAsync(command, timeout);
        return (objects, errors, complete);
    }

    [Fact]
    public async Task PsExecute_VariousObjectTypes_ProducesPsObject()
    {
        // Get-Item produces FileSystemInfo objects
        var (itemObjects, _, _) = await ExecuteAndCollectAsync("Get-Item /");
        Assert.NotEmpty(itemObjects);

        // Get-Process produces Process objects (limit to 1 for speed)
        var (procObjects, _, _) = await ExecuteAndCollectAsync(
            "Get-Process | Select-Object -First 1");
        Assert.NotEmpty(procObjects);

        // Hashtable literal produces a ps.object notification
        var (htObjects, _, _) = await ExecuteAndCollectAsync(
            "[PSCustomObject]@{ Name='test'; Value=42 }");
        Assert.NotEmpty(htObjects);

        // The server wraps object data in an ObjectData envelope with a 'properties' sub-object
        var ht = htObjects[0];
        Assert.True(ht.TryGetProperty("properties", out var propsEl),
            $"Expected 'properties' envelope in ps.object data. Got: {ht.GetRawText()[..Math.Min(300, ht.GetRawText().Length)]}");
        Assert.True(
            propsEl.TryGetProperty("Name", out _) || propsEl.TryGetProperty("name", out _),
            $"Expected 'Name' inside properties. Got: {propsEl.GetRawText()[..Math.Min(300, propsEl.GetRawText().Length)]}");
    }

    [Fact]
    public async Task PsExecute_Pipeline_StreamsMultipleObjects()
    {
        // PSCustomObject needs 2+ non-PS properties to be emitted as ps.object
        // (single-property objects are treated as text output by the server)
        var (objects, _, complete) = await ExecuteAndCollectAsync(
            "1..5 | ForEach-Object { [PSCustomObject]@{N=$_; Label=\"item$_\"} }");

        // Should receive exactly 5 ps.object notifications
        Assert.Equal(5, objects.Count);

        // Each object should have an N property (inside the 'properties' envelope) with values 1-5.
        // The server may serialize integers as numbers or strings depending on the PS pipeline.
        var values = objects
            .Select(o =>
            {
                if (!o.TryGetProperty("properties", out var props)) return -1;
                if (!props.TryGetProperty("N", out var n)) return -1;
                return n.ValueKind == JsonValueKind.Number
                    ? n.GetInt32()
                    : int.TryParse(n.GetString(), out var parsed) ? parsed : -1;
            })
            .ToList();
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, values);

        // ps.complete should report exitCode 0
        Assert.Equal(0, complete.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task PsExecute_Error_ProducesPsError()
    {
        var (_, errors, complete) = await ExecuteAndCollectAsync(
            "Write-Error 'test-error-message'");

        Assert.NotEmpty(errors);
        Assert.Contains(errors,
            e => e.Contains("test-error-message", StringComparison.Ordinal));

        // ps.complete should still arrive (command finishes despite error)
        Assert.True(complete.TryGetProperty("exitCode", out _));
    }

    [Fact]
    public async Task PsExecute_CwdTracking_PsCompleteIncludesCwd()
    {
        // A directory that exists on every OS ("/tmp" does not on Windows, where Set-Location
        // would fail and the cwd stay put).
        var target = Directory.CreateTempSubdirectory("beagle-cwd-").FullName;
        try
        {
            var (_, _, complete) = await ExecuteAndCollectAsync($"Set-Location '{target}'");

            Assert.True(complete.TryGetProperty("cwd", out var cwdEl),
                "ps.complete should include 'cwd' property");
            var cwd = cwdEl.GetString();
            Assert.NotNull(cwd);

            // PowerShell may resolve symlinks (e.g. /tmp -> /private/tmp on macOS), so compare
            // on the unique leaf name rather than the full path.
            Assert.Contains(Path.GetFileName(target), cwd!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(target); } catch { }
        }
    }

    [Fact]
    public async Task PsCancel_InterruptsLongRunning()
    {
        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "ps.complete" && e.Params is { } p)
                completeTcs.TrySetResult(p.Clone());
        }

        fixture.Bridge.NotificationReceived += OnNotification;

        try
        {
            // Start a long-running command (sleep 60 seconds)
            var execResponse = await fixture.Bridge.SendRequestAsync("ps.execute",
                new { command = "Start-Sleep -Seconds 60" });

            Assert.False(execResponse.IsError,
                $"ps.execute failed: {execResponse.Error?.Message}");

            // Give the command a moment to start executing
            await Task.Delay(500);

            // Cancel it
            var cancelResponse = await fixture.Bridge.SendRequestAsync("ps.cancel");
            Assert.False(cancelResponse.IsError,
                $"ps.cancel failed: {cancelResponse.Error?.Message}");

            var cancelResult = cancelResponse.Result!.Value;
            Assert.True(cancelResult.GetProperty("cancelled").GetBoolean());

            // ps.complete should arrive with a non-zero exit code (cancelled = -1)
            var completed = await Task.WhenAny(
                completeTcs.Task, Task.Delay(TestTimeouts.Hang));

            Assert.True(completed == completeTcs.Task,
                "Expected ps.complete after cancellation within timeout");

            var completeParams = await completeTcs.Task;
            Assert.True(completeParams.TryGetProperty("exitCode", out var exitEl));
            Assert.NotEqual(0, exitEl.GetInt32());
        }
        finally
        {
            fixture.Bridge.NotificationReceived -= OnNotification;
        }
    }

    [SkippableFact]
    public async Task PsResolveEditor_ReturnsValidEditor()
    {
        var response = await fixture.Bridge.SendRequestAsync("ps.resolveEditor");

        // PsRpcHandler.HandlePsResolveEditor consults $EDITOR / $VISUAL then falls
        // back to nano/vim/vi/nvim/emacs. On a default Windows host none of those
        // are on PATH and the handler returns InternalError. That is correct
        // server behavior — there is genuinely no editor — so visibly skip rather
        // than fail. Set $EDITOR (e.g. to "notepad") to exercise the success path.
        if (response.IsError)
        {
            var hasEditorEnv = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("EDITOR"))
                || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VISUAL"));
            Skip.If(!hasEditorEnv,
                $"No editor available on host: {response.Error?.Message}. " +
                "Set $EDITOR (or install nano/vim/vi/nvim/emacs) to run this test.");
        }

        Assert.False(response.IsError,
            $"ps.resolveEditor failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        Assert.True(result.TryGetProperty("editor", out var editorEl),
            "Result should have 'editor' property");

        var editor = editorEl.GetString();
        Assert.False(string.IsNullOrEmpty(editor),
            "Editor path should not be empty");

        Assert.True(result.TryGetProperty("args", out var argsEl),
            "Result should have 'args' property");
        Assert.Equal(JsonValueKind.Array, argsEl.ValueKind);
    }

    [Fact]
    public async Task PsResolveCommand_CmdletVsNative()
    {
        // Get-ChildItem is a PowerShell cmdlet -- should NOT recommend PTY
        var cmdletResponse = await fixture.Bridge.SendRequestAsync("ps.resolveCommand",
            new { command = "Get-ChildItem" });

        Assert.False(cmdletResponse.IsError,
            $"ps.resolveCommand failed for Get-ChildItem: {cmdletResponse.Error?.Message}");

        var cmdletResult = cmdletResponse.Result!.Value;
        Assert.True(cmdletResult.TryGetProperty("recommendPty", out var cmdletPty));
        Assert.False(cmdletPty.GetBoolean(),
            "Get-ChildItem (cmdlet) should have recommendPty=false");

        // git is a native executable -- should recommend PTY
        var gitResponse = await fixture.Bridge.SendRequestAsync("ps.resolveCommand",
            new { command = "git" });

        Assert.False(gitResponse.IsError,
            $"ps.resolveCommand failed for git: {gitResponse.Error?.Message}");

        var gitResult = gitResponse.Result!.Value;
        Assert.True(gitResult.TryGetProperty("recommendPty", out var gitPty));
        Assert.True(gitPty.GetBoolean(),
            "git (native executable) should have recommendPty=true");
    }
}
