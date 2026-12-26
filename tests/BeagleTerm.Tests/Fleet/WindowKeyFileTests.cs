using System.Security.Cryptography;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Tests.Helpers;
using Xunit;
using static BeagleTerm.Tests.Fleet.FleetQueueControlTests;

namespace BeagleTerm.Tests.Fleet;

/// <summary>A host takes the first window's key where tman reads it, and never changes a key file that is there.</summary>
public sealed class WindowKeyFileTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("window-keys");
    private string KeyPath => Path.Combine(_dir.Path, "window-keys");
    public void Dispose() => _dir.Dispose();

    private static string NewKey(ECCurve? curve = null)
    {
        using var key = ECDsa.Create(curve ?? ECCurve.NamedCurves.nistP256);
        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public void TheFirstKeyIsPutIn_ForTheOwnerOnly_AndOfferedAgainItIsThere()
    {
        var key = NewKey();
        Assert.Equal(WindowKeyState.Added, WindowKeyFile.Offer(_dir.Path, key));
        Assert.Equal(key + "\n", File.ReadAllText(KeyPath));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(KeyPath));
        Assert.Equal(WindowKeyState.Present, WindowKeyFile.Offer(_dir.Path, key));
        Assert.Single(Directory.GetFiles(_dir.Path));
    }

    [Theory]
    [InlineData(null, "Other")]
    [InlineData("", "Unusable")]
    [InlineData("# put here by hand\n", "Unusable")]
    [InlineData("not a key\n", "Unusable")]
    public void AFileThatIsThere_IsNeverChanged(string? content, string expected)
    {
        content ??= NewKey() + "  # the user's window\n";
        WriteOwn(content);
        Assert.Equal(expected, WindowKeyFile.Offer(_dir.Path, NewKey()).ToString());
        Assert.Equal(content, File.ReadAllText(KeyPath));
        Assert.Single(Directory.GetFiles(_dir.Path));
    }

    /// <summary>The key file as the user's own, whatever the umask is.</summary>
    private void WriteOwn(string content)
    {
        File.WriteAllText(KeyPath, content);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(KeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void AKeyBelowTheLinesTmanReads_IsNotThere()
    {
        var key = NewKey();
        WriteOwn(NewKey() + "\n" + string.Concat(Enumerable.Repeat("#\n", 63)) + key + "\n");
        Assert.Equal(WindowKeyState.Other, WindowKeyFile.Offer(_dir.Path, key));
    }

    [Fact]
    public void ALinkToNowhere_IsNotWrittenThrough()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_dir.Path, "elsewhere");
        File.CreateSymbolicLink(KeyPath, target);
        Assert.Equal(WindowKeyState.Unusable, WindowKeyFile.Offer(_dir.Path, NewKey()));
        Assert.False(File.Exists(target));
        Assert.Equal(target, new FileInfo(KeyPath).LinkTarget);
    }

    [Fact]
    public void AKeyAmongOthers_WithAComment_IsFound()
    {
        var key = NewKey();
        WriteOwn($"# windows\n{NewKey()}\n{key}  # laptop\n");
        Assert.Equal(WindowKeyState.Present, WindowKeyFile.Offer(_dir.Path, key));
    }

    [Fact]
    public void AFileOthersMayWrite_IsSaidToBeUnused()
    {
        if (OperatingSystem.IsWindows()) return;
        var key = NewKey();
        File.WriteAllText(KeyPath, key + "\n");
        File.SetUnixFileMode(KeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite);
        Assert.Equal(WindowKeyState.NotPrivate, WindowKeyFile.Offer(_dir.Path, key));
        Assert.Equal(WindowKeyState.NotPrivate, WindowKeyFile.Offer(_dir.Path, NewKey()));
    }

    /// <summary>
    /// The window that was first still has the file open when the next one looks: a rename holds it with the right to delete, as this
    /// handle does. Only Windows refuses a reader that does not admit that.
    /// </summary>
    [Fact]
    public void AFileTheFirstWindowStillHolds_IsReadAllTheSame()
    {
        var key = NewKey();
        WriteOwn(key + "\n");
        using var held = new FileStream(KeyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose);
        Assert.Equal(WindowKeyState.Other, WindowKeyFile.Offer(_dir.Path, NewKey()));
        Assert.Equal(WindowKeyState.Present, WindowKeyFile.Offer(_dir.Path, key));
    }

    [Fact]
    public async Task OfTwoWindowsAtOnce_OneIsTaken_AndTheOthersAreTold()
    {
        for (var round = 0; round < 20; round++)
        {
            var keys = Enumerable.Range(0, 4).Select(_ => NewKey()).ToArray();
            using var start = new Barrier(keys.Length);
            var states = await Task.WhenAll(keys.Select(k => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait(TestTimeouts.Hang);
                return WindowKeyFile.Offer(_dir.Path, k);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))).WaitAsync(TestTimeouts.Hang);
            Assert.Equal(1, states.Count(s => s == WindowKeyState.Added));
            Assert.Equal(3, states.Count(s => s == WindowKeyState.Other));
            Assert.Equal(keys[Array.IndexOf(states, WindowKeyState.Added)] + "\n", File.ReadAllText(KeyPath));
            Assert.Single(Directory.GetFiles(_dir.Path));
            File.Delete(KeyPath);
        }
    }

    [Fact]
    public void WithoutTman_NothingIsMade()
    {
        var store = Path.Combine(_dir.Path, "none");
        Assert.Equal(WindowKeyState.NoTman, WindowKeyFile.Offer(store, NewKey()));
        Assert.False(Directory.Exists(store));
    }

    [Fact]
    public void OnlyOneP256PublicKeyIsAKey()
    {
        var key = NewKey();
        Assert.Equal(key, WindowKeyFile.Canonical(key));
        Assert.Null(WindowKeyFile.Canonical(null));
        Assert.Null(WindowKeyFile.Canonical("not a key"));
        Assert.Null(WindowKeyFile.Canonical(new string('A', 4096)));
        Assert.Null(WindowKeyFile.Canonical(NewKey(ECCurve.NamedCurves.nistP384)));
        Assert.Null(WindowKeyFile.Canonical(Convert.ToBase64String([.. Convert.FromBase64String(key), 0])));
        using var secret = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Null(WindowKeyFile.Canonical(Convert.ToBase64String(secret.ExportPkcs8PrivateKey())));
    }

    [Fact]
    public async Task OnlyTheDesktopWindowHandsOverAKey()
    {
        var handler = new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(), _ => true, pid => pid) { TmanStore = () => _dir.Path };
        var key = NewKey();

        // Saying so in the request itself does not make a connection a window.
        Assert.Equal("no-identity", Reason(await Call(handler, NewPeer(), "fleet.windowKey", new { window = true, publicKey = key })));
        var phone = NewPeer();
        Assert.True(phone.Client.TryDeclareWindow(WindowOrigin.Remote));
        Assert.Equal("no-identity", Reason(await Call(handler, phone, "fleet.windowKey", new { publicKey = key })));
        const string terminal = "p-window-key";
        try
        {
            Assert.Equal("no-identity", Reason(await Call(handler, NewWindow(), "fleet.windowKey",
                new { publicKey = key, callerToken = ProcessTokens.Issue(terminal) })));
        }
        finally { ProcessTokens.Revoke(terminal); }
        Assert.Equal("bad-request", Reason(await Call(handler, NewWindow(), "fleet.windowKey", new { publicKey = "x" })));
        Assert.False(File.Exists(KeyPath));

        Assert.Equal("added", State(await Call(handler, NewWindow(), "fleet.windowKey", new { publicKey = key })));
        Assert.Equal("present", State(await Call(handler, NewWindow(), "fleet.windowKey", new { publicKey = key })));
        Assert.Equal("other", State(await Call(handler, NewWindow(), "fleet.windowKey", new { publicKey = NewKey() })));
        Assert.Equal(key + "\n", File.ReadAllText(KeyPath));
    }

    private static string? State(System.Text.Json.JsonElement reply) => reply.GetProperty("result").GetProperty("state").GetString();
}
