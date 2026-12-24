using System.Diagnostics;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The built session server, started as the window starts it, over a <c>desktops.db</c> it cannot use as it is. Real
/// processes: what is asked is whether the server the user needs comes up at all, and what it says meanwhile.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DesktopsFileStartTests : IDisposable
{
    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "BeagleTerm.SessionServer.dll");
    // Short: socket paths under it must fit sun_path.
    private readonly ShortSocketDir _root = ShortSocketDir.Create("df");
    private readonly string _data;
    private string Db => Path.Combine(_data, "desktops.db");

    public DesktopsFileStartTests() => _data = Directory.CreateDirectory(Path.Combine(_root.Path, "d")).FullName;

    public void Dispose() => _root.Dispose();

    /// <summary>Every folder the server may write is under this test's own: never the user's.</summary>
    private Process Start()
    {
        var psi = new ProcessStartInfo(LaunchDirectory.Program("dotnet"))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { ServerDll, "--local", "--idle-shutdown", "120" },
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var setting in PathSettings.All) psi.Environment[setting.Variable] = Path.Combine(_root.Path, setting.Key);
        psi.Environment["BEAGLE_DATA_DIR"] = _data;
        // The server refuses to put its socket where other users can write, which is what a group-writable umask makes.
        psi.Environment["BEAGLE_RUNTIME_DIR"] = TestTemp.CreatePrivateDirectory(Path.Combine(_root.Path, "r")).FullName;
        psi.Environment["BEAGLE_PATHS_FILE"] = Path.Combine(_root.Path, "none.conf");
        psi.Environment["BEAGLE_SERVER_LOG"] = Path.Combine(_root.Path, "server.log");
        psi.Environment["BEAGLE_SPARE_HOST"] = "off";
        psi.Environment["HOME"] = psi.Environment["USERPROFILE"] = Directory.CreateDirectory(Path.Combine(_root.Path, "h")).FullName;
        psi.Environment.Remove("BEAGLETERM_INSTANCE");
        return Process.Start(psi)!;
    }

    private static async Task EndAsync(Process server)
    {
        try { server.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        await server.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
    }

    [SkippableFact]
    public async Task ADamagedFile_DoesNotStopTheServer()
    {
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");
        await File.WriteAllBytesAsync(Db, [.. Enumerable.Repeat((byte)0x5A, 64 * 1024)]);

        using var server = Start();
        var errors = server.StandardError.ReadToEndAsync();
        try
        {
            var said = await server.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
            Assert.True(said is not null, said is null ? await errors.WaitAsync(TestTimeouts.Hang) : "");
            Assert.True(File.Exists(said), $"not a socket: {said}");
            Assert.Single(Directory.GetFiles(_data), f => Path.GetFileName(f).StartsWith("desktops.db.damaged-"));
        }
        finally { await EndAsync(server); }
    }

    [SkippableFact]
    public async Task AFileAnotherProgramHolds_IsSaidToTheWindow_AndTheServerStartsOnceItIsFree()
    {
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");
        TempStore.Migrated(Db);
        using var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Db};Pooling=False");
        other.Open();
        void Sql(string sql) { using var cmd = other.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        Sql("BEGIN IMMEDIATE");

        using var server = Start();
        _ = server.StandardError.ReadToEndAsync();
        try
        {
            var problem = BeagleTerm.Store.StoreProblemLine.Read(await server.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang));
            Assert.Contains("another program is using the file", problem);
            Assert.Contains(Db, problem);
            Sql("ROLLBACK");
            string? line;
            do line = await server.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
            while (BeagleTerm.Store.StoreProblemLine.Read(line) is not null);
            Assert.True(File.Exists(line), $"not a socket: {line}");
            Assert.DoesNotContain(Directory.GetFiles(_data), f => f.Contains(".damaged-"));
        }
        finally { await EndAsync(server); }
    }
}
