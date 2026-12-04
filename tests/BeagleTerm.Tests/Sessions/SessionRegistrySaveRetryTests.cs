using BeagleTerm.Sessions;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

#pragma warning disable CS0618 // the obsolete KDL registry is still what SessionServer.SaveState writes
/// <summary>
/// <c>SessionRegistry.Save</c> replaces its file atomically (temp file, then <c>File.Move</c> with
/// overwrite) and retries briefly when a sibling writer still holds the target. It retried only on
/// <c>IOException</c>; Windows reports a replace that loses that race as
/// <c>UnauthorizedAccessException</c>, so the one failure the retry exists for escaped on the first
/// attempt — and, unguarded in <c>SessionServer.DisposeAsync</c>, took the listener's close with it.
/// </summary>
public class SessionRegistrySaveRetryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"beagleterm-registry-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }

    [SkippableFact]
    public async Task Save_RetriesWhileAnotherHandleBrieflyHoldsTheFile()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "replacing a file another handle holds only fails on Windows");

        var path = Path.Combine(_dir, "sessions.kdl");
        var registry = new SessionRegistry(path);
        registry.Save([]);

        // A reader that does not share delete: the replace is denied until it lets go, which is
        // what a sibling daemon mid-read (or mid-replace) of the shared file looks like.
        var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        // A dedicated thread, not the pool: Save sleeps between attempts (~500ms in all), and a
        // pool task scheduled behind a loaded run released the handle only after the retries
        // were spent — a failure of the test's timing, not of the retry.
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaser = new Thread(() =>
        {
            Thread.Sleep(60);
            holder.Dispose();
            released.TrySetResult();
        }) { IsBackground = true };
        releaser.Start();

        var fault = Record.Exception(() => registry.Save(
        [
            new SessionInfo { Id = "after-the-race", Name = "s", Command = "sh", Cwd = "/", Host = "local" },
        ]));
        await released.Task.WaitAsync(TestTimeouts.Hang);

        Assert.Null(fault);
        Assert.Equal("after-the-race", Assert.Single(registry.Load()).Id);
    }
}
