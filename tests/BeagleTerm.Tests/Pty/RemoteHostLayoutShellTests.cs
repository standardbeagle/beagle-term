using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// Runs <see cref="RemoteHostLayout.SocketPathPrologue"/> in a real <c>sh</c> against the shared
/// socket vectors (<c>tests/fixtures/paths-vectors.json</c>), so the host's copy of the rule names
/// the socket the daemon there binds — the copy that cannot call <see cref="SocketPathBuilder"/>.
/// String-shape tests (<see cref="RemoteHostLayoutTests"/>) cannot catch a quoting or expansion
/// mistake; this can. Needs a POSIX sh and sha256sum, so it runs on Linux/macOS hosts; on Windows
/// <c>RemoteHostLayoutWslTests</c> runs the scripts in WSL.
/// </summary>
public sealed class RemoteHostLayoutShellTests
{
    private static JsonElement Vectors()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln")))
            dir = dir.Parent;
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "tests", "fixtures", "paths-vectors.json"))).RootElement;
    }

    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Vectors().GetProperty("sockets").EnumerateArray())
            if (c.GetProperty("socketName").GetString() == RemoteHostLayout.SocketName)
                data.Add(c.GetProperty("name").GetString()!);
        return data;
    }

    private static string RunPrologue(string instance, IDictionary<string, string?> env)
    {
        var userTag = env["USER_TAG"];
        // `id` is shadowed so the vector's user, not the account running the test, is the host's.
        var script = $"id() {{ echo '{userTag}'; }}; {RemoteHostLayout.For(instance).SocketPathPrologue}; printf '%s' \"$SOCK\"";
        var psi = new ProcessStartInfo("/bin/sh") { WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        psi.Environment.Clear();
        psi.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
        foreach (var (k, v) in env)
            if (k != "USER_TAG" && v is not null) psi.Environment[k] = v;

        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "prologue did not finish");
        Assert.True(p.ExitCode == 0, stderr.Result);
        return stdout.Result;
    }

    [SkippableTheory]
    [MemberData(nameof(Cases))]
    public void Prologue_NamesTheSocketTheDaemonBinds(string name)
    {
        Skip.If(OperatingSystem.IsWindows() || !File.Exists("/bin/sh"), "needs a POSIX sh (WSL variant covers Windows)");

        var c = Vectors().GetProperty("sockets").EnumerateArray().Single(v => v.GetProperty("name").GetString() == name);
        var i = c.GetProperty("input");
        string? S(string key) => i.GetProperty(key).ValueKind == JsonValueKind.Null ? null : i.GetProperty(key).GetString();

        // A vector's xdgRuntimeDir is one that EXISTS (SocketInputs), and the host only uses the
        // variable when its directory is there, as the daemon does. So the vector's directory is
        // made, under a short /tmp prefix (a vector names /run/user/1000, which the runner may not
        // have), and the expected path carries the same prefix.
        var xdg = S("xdgRuntimeDir");
        string? xdgRoot = null, realXdg = null;
        if (xdg is not null)
        {
            xdgRoot = $"/tmp/btx{Guid.NewGuid().ToString("N")[..6]}";
            realXdg = Directory.CreateDirectory(xdgRoot + xdg).FullName;
        }
        try
        {
            var home = "/nonexistent/bt-shell-home-none";
            var sock = RunPrologue(S("instance")!, new Dictionary<string, string?>
            {
                ["HOME"] = home,
                ["USER_TAG"] = S("userTag"),
                ["TMPDIR"] = S("tempDir"),
                ["XDG_RUNTIME_DIR"] = realXdg,
                [PathSettings.InfoFor(PathSetting.Runtime).Variable] = S("runtimeRoot"),
            });

            if (c.GetProperty("expected").ValueKind == JsonValueKind.Null)
            {
                Assert.True(sock.Length > SocketPathBuilder.MaxSocketPathBytes, sock); // the daemon refuses to start; nothing fits
                return;
            }
            var expected = c.GetProperty("expected").GetString()!;
            if (xdg is not null && expected.StartsWith(xdg + "/", StringComparison.Ordinal))
            {
                expected = xdgRoot + expected;
                Assert.True(expected.Length <= SocketPathBuilder.MaxSocketPathBytes, $"the /tmp prefix pushed {expected} past the limit");
            }
            Assert.Equal(expected, sock);
        }
        finally
        {
            if (xdgRoot is not null) try { Directory.Delete(xdgRoot, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// XDG_RUNTIME_DIR set to a directory that does not exist is no runtime directory at all: the
    /// daemon (<see cref="SocketPathBuilder.CurrentInputs"/>) falls back to the temp directory, so
    /// the host's prologue must too. WSL exports <c>/mnt/wslg/runtime-dir</c> before WSLg has made
    /// it; the prologue used to name the socket under it anyway, the start script watched a path
    /// nothing would bind, and stopped the daemon that had bound <c>/tmp/beagle-term-&lt;user&gt;-&lt;instance&gt;</c>.
    /// </summary>
    [SkippableTheory]
    [InlineData("default", "/work/t/beagle-term-e2e/session-server.sock")]
    [InlineData("e2e", "/work/t/beagle-term-e2e-e2e/session-server.sock")]
    public void Prologue_IgnoresAnXdgRuntimeDirThatDoesNotExist(string instance, string expected)
    {
        Skip.If(OperatingSystem.IsWindows() || !File.Exists("/bin/sh"), "needs a POSIX sh (WSL variant covers Windows)");

        var missing = $"/nonexistent/btx-missing-{Guid.NewGuid():N}/runtime-dir";
        Assert.False(Directory.Exists(missing));

        var sock = RunPrologue(instance, new Dictionary<string, string?>
        {
            ["HOME"] = "/nonexistent/bt-shell-home-none",
            ["USER_TAG"] = "e2e",
            // Only a string to the prologue, which names a path under it and opens nothing there.
            ["TMPDIR"] = "/work/t",
            ["XDG_RUNTIME_DIR"] = missing,
        });

        Assert.Equal(expected, sock);
        // And the daemon's own rule agrees: a missing directory is not an XdgRuntimeDir input.
        Assert.Equal(expected, SocketPathBuilder.Build(RemoteHostLayout.SocketName,
            new SocketPathBuilder.SocketInputs(null, null, "/work/t", "e2e", instance)).Replace('\\', '/'));
    }

    public static TheoryData<string> InstanceCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Vectors().GetProperty("instances").EnumerateArray()) data.Add(c.GetProperty("name").GetString()!);
        return data;
    }

    /// <summary>
    /// The layout a host script is built from names the server directory the shared vectors give
    /// (bctl's relay is held to the same vectors), and a script that spells it - the deploy lock -
    /// expands to it in a real sh.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(InstanceCases))]
    public void Layout_NamesTheVectorsServerDirectory(string name)
    {
        var c = Vectors().GetProperty("instances").EnumerateArray().Single(v => v.GetProperty("name").GetString() == name);
        var layout = RemoteHostLayout.For(c.GetProperty("input").GetString());
        var dir = c.GetProperty("serverDirName").GetString()!;
        Assert.Equal(c.GetProperty("normalized").GetString(), layout.Instance);
        Assert.Equal(dir, layout.ServerDirName);

        Skip.If(OperatingSystem.IsWindows() || !File.Exists("/bin/sh"), "needs a POSIX sh");
        var psi = new ProcessStartInfo("/bin/sh") { WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"{layout.DeployLockPathScript}; printf '%s' \"$_LOCK\"");
        psi.Environment.Clear();
        psi.Environment["HOME"] = "/home/vec";
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "script did not finish");
        Assert.Equal($"/home/vec/{dir}.deploy.lock", stdout.Result);
    }

    /// <summary>
    /// The XDG directory appeared after the daemon bound the temp directory (WSLg, on a freshly booted
    /// distro): the prologue finds the daemon there rather than naming an empty path under XDG —
    /// which the --attach relay reported as "Socket not found", and the connect answered by starting
    /// a second daemon. With no socket anywhere it names the XDG path, where a start would bind.
    /// </summary>
    [SkippableTheory]
    [InlineData("default", "beagle-term-e2e")]
    [InlineData("e2e", "beagle-term-e2e-e2e")]
    public void Prologue_FindsADaemonThatBoundTheTempDirectoryBeforeXdgExisted(string instance, string tempDirName)
    {
        Skip.If(OperatingSystem.IsWindows() || !File.Exists("/bin/sh"), "needs a POSIX sh (WSL variant covers Windows)");

        using var rootTmp = ShortSocketDir.Create("btf");
        var root = rootTmp.Path;
        var xdg = Directory.CreateDirectory(Path.Combine(root, "xdg")).FullName;
        var tmp = Directory.CreateDirectory(Path.Combine(root, "t")).FullName;
        var env = new Dictionary<string, string?>
        {
            ["HOME"] = Path.Combine(root, "home"),
            ["USER_TAG"] = "e2e",
            ["TMPDIR"] = tmp,
            ["XDG_RUNTIME_DIR"] = xdg,
        };
        // Both expectations by the daemon's own rule (SocketPathBuilder, held to the same vectors as the
        // prologue), so a long temp directory on the machine running this takes the same fallback on
        // both sides instead of failing the comparison.
        var xdgSock = SocketPathBuilder.Build(RemoteHostLayout.SocketName, new SocketPathBuilder.SocketInputs(null, xdg, tmp, "e2e", instance));
        Assert.Equal(xdgSock, RunPrologue(instance, env));

        var tempSock = SocketPathBuilder.Build(RemoteHostLayout.SocketName, new SocketPathBuilder.SocketInputs(null, null, tmp, "e2e", instance));
        if (tempSock.EndsWith("/session-server.sock", StringComparison.Ordinal)) // the natural name, when it fits
            Assert.Equal($"{tmp}/{tempDirName}/session-server.sock", tempSock);
        Directory.CreateDirectory(Path.GetDirectoryName(tempSock)!);
        using (var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
                   System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified))
        {
            s.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(tempSock));
            s.Listen();
            Assert.Equal(tempSock, RunPrologue(instance, env));
        }
    }

    /// <summary>The host reads its own paths.conf: last runtime line, quotes stripped, ~ expanded.</summary>
    [SkippableFact]
    public void Prologue_ReadsTheRuntimeKeyFromTheHostsSettingsFile()
    {
        Skip.If(OperatingSystem.IsWindows() || !File.Exists("/bin/sh"), "needs a POSIX sh");

        using var homeTmp = ShortSocketDir.Create("home");
        var home = homeTmp.Path;
        var conf = Path.Combine(home, ".config", "beagleterm");
        Directory.CreateDirectory(conf);
        File.WriteAllText(Path.Combine(conf, "paths.conf"),
            "# test\nruntime = /ignored\n  runtime = \"~/rt\"  \ndata = /d\n");

        var env = new Dictionary<string, string?> { ["HOME"] = home, ["USER_TAG"] = "beagle", ["TMPDIR"] = "/work/t" };
        Assert.Equal($"{home}/rt/session-server.sock", RunPrologue("default", env));
        Assert.Equal($"{home}/rt/dev/session-server.sock", RunPrologue("dev", env));

        // The variable outranks the file, as it does in PathSettings.
        env[PathSettings.InfoFor(PathSetting.Runtime).Variable] = "/env-rt";
        Assert.Equal("/env-rt/session-server.sock", RunPrologue("default", env));
    }
}
