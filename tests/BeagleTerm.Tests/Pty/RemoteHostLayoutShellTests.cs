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
        var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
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

        var home = Path.Combine(Path.GetTempPath(), "bt-shell-home-none");
        var sock = RunPrologue(S("instance")!, new Dictionary<string, string?>
        {
            ["HOME"] = home,
            ["USER_TAG"] = S("userTag"),
            ["TMPDIR"] = S("tempDir"),
            ["XDG_RUNTIME_DIR"] = S("xdgRuntimeDir"),
            [PathSettings.InfoFor(PathSetting.Runtime).Variable] = S("runtimeRoot"),
        });

        if (c.GetProperty("expected").ValueKind == JsonValueKind.Null)
            Assert.True(sock.Length > SocketPathBuilder.MaxSocketPathBytes, sock); // the daemon refuses to start; nothing fits
        else
            Assert.Equal(c.GetProperty("expected").GetString(), sock);
    }

    public static TheoryData<string> InstanceCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Vectors().GetProperty("instances").EnumerateArray()) data.Add(c.GetProperty("name").GetString()!);
        return data;
    }

    /// <summary>
    /// The layout a host script is built from names the server directory the shared vectors give
    /// (beaglectl's relay is held to the same vectors), and a script that spells it - the deploy lock -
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
        var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"{layout.DeployLockPathScript}; printf '%s' \"$_LOCK\"");
        psi.Environment.Clear();
        psi.Environment["HOME"] = "/home/vec";
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "script did not finish");
        Assert.Equal($"/home/vec/{dir}.deploy.lock", stdout.Result);
    }

    /// <summary>The host reads its own paths.conf: last runtime line, quotes stripped, ~ expanded.</summary>
    [SkippableFact]
    public void Prologue_ReadsTheRuntimeKeyFromTheHostsSettingsFile()
    {
        Skip.If(OperatingSystem.IsWindows() || !File.Exists("/bin/sh"), "needs a POSIX sh");

        var home = Directory.CreateTempSubdirectory("bt-shell-home").FullName;
        try
        {
            var conf = Path.Combine(home, ".config", "beagleterm");
            Directory.CreateDirectory(conf);
            File.WriteAllText(Path.Combine(conf, "paths.conf"),
                "# test\nruntime = /ignored\n  runtime = \"~/rt\"  \ndata = /d\n");

            var env = new Dictionary<string, string?> { ["HOME"] = home, ["USER_TAG"] = "beagle", ["TMPDIR"] = "/tmp" };
            Assert.Equal($"{home}/rt/session-server.sock", RunPrologue("default", env));
            Assert.Equal($"{home}/rt/dev/session-server.sock", RunPrologue("dev", env));

            // The variable outranks the file, as it does in PathSettings.
            env[PathSettings.InfoFor(PathSetting.Runtime).Variable] = "/env-rt";
            Assert.Equal("/env-rt/session-server.sock", RunPrologue("default", env));
        }
        finally { Directory.Delete(home, recursive: true); }
    }
}
