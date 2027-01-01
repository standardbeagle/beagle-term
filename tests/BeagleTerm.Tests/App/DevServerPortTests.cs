using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using BeagleTerm.App;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The dev backend's port, when another program takes it in the moment before the backend binds it: one the backend chose is
/// left for another, one it was told to use is named in a sentence. Both used to end in a crash report.
/// </summary>
public sealed class DevServerPortTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("btport");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task AChosenPortTakenBeforeItIsBound_IsLeftForAnother_AndTheTokenIsWrittenForThatOne()
    {
        TcpListener? holder = null;
        try
        {
            var asked = 0;
            using var transport = new WebSocketTransport(0)
            {
                ChoosePort = () =>
                {
                    asked++;
                    if (holder is not null) return LoopbackListener.FreePort();
                    // The other program has it already. Chosen first and bound after, a test beside this one could take it in between.
                    holder = new TcpListener(IPAddress.Loopback, 0);
                    holder.Start();
                    return ((IPEndPoint)holder.LocalEndpoint).Port;
                }
            };
            var tokens = Path.Combine(_temp.Path, "dev");
            using var token = DevServerToken.New(port => Path.Combine(tokens, $"devserver-{port}.token"));
            transport.RequiredToken = token;

            await DevServer.ListenAsync(transport, token, CancellationToken.None);

            Assert.True(asked > 1);
            Assert.NotEqual(((IPEndPoint)holder!.LocalEndpoint).Port, transport.Port);
            var written = Assert.Single(Directory.GetFiles(tokens));
            Assert.Equal($"devserver-{transport.Port}.token", Path.GetFileName(written));
            Assert.Equal(token.Value, File.ReadAllText(written));
            using var http = new HttpClient();
            var health = await http.GetStringAsync($"http://127.0.0.1:{transport.Port}/health").WaitAsync(TestTimeouts.Hang);
            Assert.Contains($"ws://localhost:{transport.Port}\"", health);
        }
        finally
        {
            holder?.Stop();
        }
    }

    [Fact]
    public void WhenEveryChosenPortIsTaken_ItStopsTrying()
    {
        using var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        var taken = ((IPEndPoint)holder.LocalEndpoint).Port;
        var asked = 0;

        Assert.ThrowsAny<HttpListenerException>(() =>
            LoopbackListener.StartOnFreePort(() => { asked++; return taken; }, "localhost", "127.0.0.1"));

        Assert.Equal(LoopbackListener.MaxTries, asked);
    }
}

/// <summary>The same, by the backend as a process of its own: what it prints, how it ends, and what it leaves behind.</summary>
[Trait("Category", "Integration")]
public sealed class DevServerPortProcessTests : IAsyncLifetime
{
    private readonly TestTempDir _temp = TestTempDir.Create("btportp");
    private readonly ShortSocketDir _runtime = ShortSocketDir.Create("dp");
    private readonly string _instance = BeagleTermPaths.Normalize($"t{Guid.NewGuid():N}"[..8]);

    private string Crash => Path.Combine(_temp.Path, "crash");
    private string TokenFile => Path.Combine(_temp.Path, "token", "t.token");

    private Process _sessionServer = null!;

    /// <summary>
    /// The session server the backend finds. One the backend started itself would outlive it, and still be starting when a
    /// backend without a port has ended, so nobody could stop it.
    /// </summary>
    public async Task InitializeAsync()
    {
        _sessionServer = Process.Start(Command("BeagleTerm.SessionServer.dll", "--local", "--idle-shutdown", "120"))!;
        _ = _sessionServer.StandardError.ReadToEndAsync();
        Assert.NotNull(await _sessionServer.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang)); // where it listens
        _ = _sessionServer.StandardOutput.ReadToEndAsync();
    }

    public Task DisposeAsync()
    {
        End(_sessionServer);
        _runtime.Dispose();
        _temp.Dispose();
        return Task.CompletedTask;
    }

    private static void End(Process process)
    {
        using (process)
        {
            if (process.HasExited) return;
            process.Kill(entireProcessTree: true);
            process.WaitForExit(TestTimeouts.Hang);
        }
    }

    [Fact]
    public async Task Port0_TakesAFreeOne_AndPrintsIt()
    {
        var backend = Process.Start(Command("BeagleTerm.dll", "--dev-server", "--port", "0"))!;
        try
        {
            var errors = backend.StandardError.ReadToEndAsync();
            if (await PrintedPortAsync(backend) is not { } port)
            {
                Assert.Fail($"it ended without a port: {await errors.WaitAsync(TestTimeouts.Hang)}");
                return;
            }
            Assert.NotEqual(0, port);
            _ = backend.StandardOutput.ReadToEndAsync();

            using var http = new HttpClient();
            var health = await http.GetStringAsync($"http://127.0.0.1:{port}/health").WaitAsync(TestTimeouts.Hang);
            Assert.Contains($"\"pid\":{backend.Id}", health);
        }
        finally
        {
            End(backend);
        }
    }

    [Fact]
    public async Task ANamedPortThatIsTaken_IsOneSentence_AndACleanExit()
    {
        using var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        var port = ((IPEndPoint)holder.LocalEndpoint).Port;

        var backend = Process.Start(Command("BeagleTerm.dll", "--dev-server", "--port", $"{port}"))!;
        try
        {
            var output = backend.StandardOutput.ReadToEndAsync();
            var errors = backend.StandardError.ReadToEndAsync();
            await backend.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);

            var said = (await errors.WaitAsync(TestTimeouts.Hang)).Trim();
            Assert.StartsWith($"Port {port} is already in use", said);
            Assert.DoesNotContain('\n', said);
            // Who has it is known where ss is (iproute2); elsewhere the sentence names the port alone.
            if (said.Contains("(process ")) Assert.Contains($"(process {Environment.ProcessId})", said);
            Assert.Equal(1, backend.ExitCode);
            Assert.False(Directory.Exists(Crash) && Directory.EnumerateFiles(Crash, "*", SearchOption.AllDirectories).Any(),
                "a crash report was written");
            Assert.False(File.Exists(TokenFile), "a token was written for a port it never had");
            Assert.DoesNotContain("listening on", await output.WaitAsync(TestTimeouts.Hang));
        }
        finally
        {
            End(backend);
        }
    }

    /// <summary>The port in the "listening on" line; null when the backend ended without one.</summary>
    private static async Task<int?> PrintedPortAsync(Process backend)
    {
        while (await backend.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang) is { } line)
            if (Regex.Match(line, @"listening on ws://localhost:(\d+)") is { Success: true } m) return int.Parse(m.Groups[1].Value);
        return null;
    }

    /// <summary>One of our programs, in an instance and folders of this test's own.</summary>
    private ProcessStartInfo Command(string dll, params string[] args)
    {
        var psi = new ProcessStartInfo(LaunchDirectory.Program("dotnet"))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, dll));
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        foreach (var setting in PathSettings.All) psi.Environment[setting.Variable] = Path.Combine(_temp.Path, setting.Variable);
        psi.Environment["BEAGLE_CRASH_DIR"] = Crash;
        psi.Environment["BEAGLE_RUNTIME_DIR"] = _runtime.Path;
        psi.Environment["BEAGLE_PATHS_FILE"] = Path.Combine(_temp.Path, "paths.conf.absent");
        psi.Environment["BEAGLE_DEBUG_LOG_DIR"] = Path.Combine(_temp.Path, "logs");
        psi.Environment["BEAGLE_SERVER_LOG"] = Path.Combine(_temp.Path, "server.log");
        psi.Environment["BEAGLE_SPARE_HOST"] = "off";
        psi.Environment["BEAGLE_PTY_HOST"] = "off";
        psi.Environment[BeagleTermPaths.InstanceVariable] = _instance;
        psi.Environment[DevServerToken.FileVariable] = TokenFile;
        // No crash dialog on somebody's desktop, should it crash after all.
        psi.Environment.Remove("DISPLAY");
        psi.Environment.Remove("WAYLAND_DISPLAY");
        return psi;
    }
}
