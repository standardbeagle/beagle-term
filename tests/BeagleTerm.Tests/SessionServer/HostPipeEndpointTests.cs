using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's helper links (runspace hosts, the PTY host, a live upgrade's handover) listen in this user's private
/// runtime directory on Unix, never at <c>$TMPDIR/CoreFxPipe_&lt;name&gt;</c>.
///
/// <para>The fault: .NET makes a named pipe on Unix a socket at <c>$TMPDIR/CoreFxPipe_&lt;name&gt;</c>, a predictable name in
/// a directory every user can write (another user could take it first, and the link never came up), and a dependence
/// on the temp directory's state. A rooted pipe name is used as the socket path as it stands.</para>
///
/// <para>Every endpoint here is made under a PRIVATE runtime root given as injected <see cref="PathSettings"/>: resolving
/// <see cref="PathSettings.Current"/> would make the developer's real runtime directory and bind sockets in it. Injected,
/// not set in the environment, so the class needs no serial collection.</para>
/// </summary>
public sealed class HostPipeEndpointTests : IDisposable
{
    private readonly ShortSocketDir _temp = ShortSocketDir.Create("hp");
    private string _runtime => _temp.Path;
    private readonly PathSettings _settings;

    public HostPipeEndpointTests()
    {
        var runtimeVariable = PathSettings.InfoFor(PathSetting.Runtime).Variable;
        _settings = PathSettings.Resolve(v => v == runtimeVariable ? _runtime : null, null, null, _runtime);
    }

    public void Dispose()
    {
        _temp.Dispose();
    }

    [SkippableFact]
    public void AnEndpoint_IsUnderTheGivenRuntimeRoot_NotTheProcessDefault()
    {
        Skip.If(OperatingSystem.IsWindows(), "a Windows pipe name is a kernel name, not a path");

        var endpoint = HostPipeEndpoint.For("bpsh-v1-test", _settings);

        Assert.StartsWith(_runtime + Path.DirectorySeparatorChar, endpoint);
        Assert.Equal((UnixFileMode)0x1C0, File.GetUnixFileMode(Path.GetDirectoryName(endpoint)!) & (UnixFileMode)0x1FF); // 0700
    }

    [SkippableFact]
    public void AHandoverPipe_IsASocketInThePrivateRuntimeDirectory()
    {
        Skip.If(OperatingSystem.IsWindows(), "a Windows pipe name is a kernel name, not a path");
        var name = PipeHandoverWire.NewName(_settings);

        Assert.True(Path.IsPathRooted(name), name);
        Assert.DoesNotContain("CoreFxPipe_", name);
        Assert.EndsWith(".sock", name);
        Assert.StartsWith(_runtime + Path.DirectorySeparatorChar, name);
        Assert.Equal((UnixFileMode)0x1C0, File.GetUnixFileMode(Path.GetDirectoryName(name)!) & (UnixFileMode)0x1FF); // 0700
    }

    [SkippableFact]
    public async Task ARootedPipeName_CarriesAConnection()
    {
        Skip.If(OperatingSystem.IsWindows(), "a Windows pipe name is a kernel name, not a path");
        var name = PipeHandoverWire.NewName(_settings);
        await using var server = PipeHandoverWire.Listen(name);
        var accept = PipeHandoverWire.AcceptAsync(server, 0, TestTimeouts.Hang, CancellationToken.None);

        using var client = await PipeHandoverWire.ConnectAsync(name, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        using var donor = await accept.WaitAsync(TestTimeouts.Hang);
        await client.SendAsync("hello", null, CancellationToken.None);
        var got = await donor!.ReceiveAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.Equal("hello", got["type"]?.GetValue<string>());
        Assert.True(File.Exists(name), "the socket is at the rooted path itself");
    }

    /// <summary>
    /// The lock is what says "a host runs", to this build and to the one before: its name does not follow the socket's,
    /// which becomes a digest where the runtime directory is long.
    /// </summary>
    [Fact]
    public void ThePtyHostLock_HasTheNameEarlierBuildsGaveIt_EvenWhenTheSocketsNameIsADigest()
    {
        var root = Path.Combine(_runtime, "install-root");
        var options = new PtyHostRouting.Options("/run/user/1000/beagle-term/0123456789abcdef.sock", "src", root, null, [])
        {
            PlainName = "bpty-v1-abc",
            CopiesRoot = Path.Combine(_runtime, "copies"), // where the copies go does not move the lock
        };

        Assert.Equal(Path.Combine(root, "bpty-v1-abc.lock"), options.LockPath);
    }

    /// <summary>Clearing the folder the copies were in may empty it, and the host still keeps its lock there.</summary>
    [Fact]
    public void ThePtyHostsLockFolder_IsThere_AfterTheFormerCopiesAreCleared()
    {
        string Write(string relative)
        {
            var path = Path.Combine(_runtime, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
            return path;
        }
        Write("src/" + PtyHostRouting.HostDll);
        var old = Write("lock-folder/0123456789abcdef/" + PtyHostRouting.HostDll);
        var options = new PtyHostRouting.Options("p", Path.Combine(_runtime, "src"), Path.Combine(_runtime, "lock-folder"), null, [])
        {
            CopiesRoot = Path.Combine(_runtime, "copies"),
        };

        var dir = PtyHostRouting.MakeReady(options, sweepFormer: true);

        Assert.True(File.Exists(Path.Combine(dir, PtyHostRouting.HostDll)));
        Assert.False(File.Exists(old));
        Assert.True(Directory.Exists(options.InstallRoot));
    }

    /// <summary>A killed host cannot remove its own socket: whoever ended it does, and never anything that is not a socket path.</summary>
    [SkippableFact]
    public void Remove_DeletesAnEndpointsSocket_AndLeavesAPlainNameAlone()
    {
        Skip.If(OperatingSystem.IsWindows(), "a Windows pipe name is a kernel name, not a path");
        var endpoint = HostPipeEndpoint.For("bpsh-v1-killed", _settings);
        File.WriteAllText(endpoint, "");

        HostPipeEndpoint.Remove("bpsh-v1-killed"); // names no file here
        Assert.True(File.Exists(endpoint));
        HostPipeEndpoint.Remove(endpoint);
        Assert.False(File.Exists(endpoint));
        HostPipeEndpoint.Remove(endpoint); // gone already: nothing to say
    }

    /// <summary>The PTY host's lock is named after its endpoint's label, inside the install root, whatever the endpoint.</summary>
    [Fact]
    public void ThePtyHostLock_StaysInTheInstallRoot_ForASocketPathEndpoint()
    {
        var root = Path.Combine(_runtime, "install-root");
        var options = new PtyHostRouting.Options("/run/user/1000/beagle-term/bpty-v1-abc.sock", "src", root, null, []);

        Assert.Equal(Path.Combine(root, "bpty-v1-abc.lock"), options.LockPath);
    }
}
