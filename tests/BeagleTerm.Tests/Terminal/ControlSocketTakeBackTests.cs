using System.Net.Sockets;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary>
/// Two windows of one instance share the control socket's path, and the later one has it. When it went, by a crash or a
/// close, bctl could not reach the window that was still open (E2E, 2027-01-01: held-elsewhere.spec before focus.spec).
/// </summary>
public class ControlSocketTakeBackTests
{
    private static ControlSocket Window(PrivatePaths paths, TimeSpan? checkEvery = null) =>
        new(Path.Combine(paths.Root, "control.sock"), paths) { CheckEvery = checkEvery ?? Timeout.InfiniteTimeSpan };

    private static async Task<bool> AnswersAsync(ControlSocket window)
    {
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { await client.ConnectAsync(new UnixDomainSocketEndPoint(window.SocketPath)); return true; }
        catch (SocketException) { return false; }
    }

    [Fact]
    public async Task AFileACrashedWindowLeft_IsTakenBackAtTheSecondRefusal()
    {
        using var paths = PrivatePaths.Create();
        await using var window = Window(paths);
        await window.StartAsync();
        // What a killed window leaves: a file nobody listens on.
        File.Delete(window.SocketPath);
        await File.WriteAllTextAsync(window.SocketPath, "");
        Assert.False(await AnswersAsync(window));

        Assert.False(await window.CheckAsync());
        Assert.True(await window.CheckAsync());

        Assert.True(await AnswersAsync(window));
        Assert.True(window.IsListening);
    }

    [Fact]
    public async Task APathTheOtherWindowClosed_IsTakenBackWithThisWindowsKey()
    {
        using var paths = PrivatePaths.Create();
        await using var first = Window(paths);
        await first.StartAsync();
        var second = Window(paths);
        await second.StartAsync();
        Assert.Equal(second.AuthKey, ControlSocketInfo.Read(paths: paths)!.AuthKey);

        await second.DisposeAsync();
        Assert.True(await first.CheckAsync());

        Assert.True(await AnswersAsync(first));
        Assert.Equal(first.AuthKey, ControlSocketInfo.Read(paths: paths)!.AuthKey);
    }

    [Fact]
    public async Task APathAnotherWindowAnswersOn_IsLeftToIt()
    {
        using var paths = PrivatePaths.Create();
        await using var first = Window(paths);
        await first.StartAsync();
        await using var second = Window(paths);
        await second.StartAsync();

        Assert.False(await first.CheckAsync());
        Assert.False(await first.CheckAsync());

        Assert.Equal(second.AuthKey, ControlSocketInfo.Read(paths: paths)!.AuthKey);
    }

    [Fact]
    public async Task ClosingTheFirstWindow_KeepsTheOthersDiscoveryFile()
    {
        using var paths = PrivatePaths.Create();
        var first = Window(paths);
        await first.StartAsync();
        await using var second = Window(paths);
        await second.StartAsync();

        await first.DisposeAsync();

        Assert.Equal(second.AuthKey, ControlSocketInfo.Read(paths: paths)!.AuthKey);
    }

    [Fact]
    public async Task AnOpenWindowLooksByItself()
    {
        using var paths = PrivatePaths.Create();
        await using var window = Window(paths, TimeSpan.FromMilliseconds(20));
        await window.StartAsync();
        File.Delete(window.SocketPath);

        using var hang = new CancellationTokenSource(TestTimeouts.Hang);
        while (!await AnswersAsync(window)) await Task.Delay(20, hang.Token);
    }
}
