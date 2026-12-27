using System.Diagnostics;
using Xunit;

namespace BeagleTerm.Tests.FleetCores;

/// <summary>
/// A fleet booking (FLEET_RUN_CORES=N) as the build applies it: scripts/fleet-cores.props caps each C# compiler's
/// thread pool at max(2, N/2) workers (in hex, as the runtime reads it) and gives it workstation GC, and
/// scripts/fleet-cores.ps1 gives MSBuild -m:N and lowers DOTNET_PROCESSOR_COUNT. Unset or malformed, neither
/// adds anything. Each case runs in a child process with its own environment, so nothing here touches this
/// process's (the suite itself may run under a booking).
/// </summary>
public class FleetCoresTests
{
    private static string RepoFile(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine([dir.FullName, .. parts]);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"{Path.Combine(parts)} not found above the test directory");
    }

    private static (int Code, string Output) Run(string exe, IEnumerable<string> args, IDictionary<string, string?> env)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(exe))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            // Not the process's folder: tests running beside this one move it, and may have deleted it by now.
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // The test host's own MSBuild locations would steer a child `dotnet msbuild` at this SDK's internals.
        foreach (var key in psi.Environment.Keys.ToList())
        {
            if (key.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase)) psi.Environment.Remove(key);
        }
        psi.Environment.Remove("FLEET_RUN_CORES");
        psi.Environment.Remove("DOTNET_PROCESSOR_COUNT");
        foreach (var (k, v) in env)
        {
            if (v is null) psi.Environment.Remove(k);
            else psi.Environment[k] = v;
        }

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(120_000), $"{exe} did not finish");
        return (process.ExitCode, (stdout.Result + stderr.Result).Trim());
    }

    /// <summary>CscEnvironment as scripts/fleet-cores.props leaves it, evaluated by MSBuild under the given booking.</summary>
    internal static string CscEnvironment(string? cores, params string[] properties)
    {
        var dir = TestTemp.CreateSubdirectory("fleet-cores-props-").FullName;
        try
        {
            var project = Path.Combine(dir, "probe.proj");
            File.WriteAllText(project,
                $"<Project><Import Project=\"{RepoFile("scripts", "fleet-cores.props")}\" /><Target Name=\"Build\" /></Project>");
            var args = new List<string> { "msbuild", project, "-nologo", "-getProperty:CscEnvironment" };
            args.AddRange(properties.Select(p => "-p:" + p));
            var (code, output) = Run("dotnet", args, new Dictionary<string, string?> { ["FLEET_RUN_CORES"] = cores });
            Assert.True(code == 0, $"dotnet msbuild failed ({code}): {output}");
            return output;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Theory]
    [InlineData("6", "3", "3")]    // half the booking: two compilers overlap mid-graph
    [InlineData("7", "3", "3")]
    [InlineData("2", "2", "2")]    // never below two workers
    [InlineData("1", "2", "2")]
    [InlineData("40", "20", "14")] // the thread-pool cap in hex, as the runtime parses DOTNET_ThreadPool_*: 0x14 = 20
    public void Booking_HalvesEachCompilersProcessorsAndThreadPool_WithWorkstationGcAndNoTieredPgo(
        string cores, string workers, string hexWorkers)
    {
        Assert.Equal(
            $";DOTNET_PROCESSOR_COUNT={workers};DOTNET_ThreadPool_ForceMaxWorkerThreads={hexWorkers};DOTNET_gcServer=0;DOTNET_TieredPGO=0",
            CscEnvironment(cores));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("six")]
    [InlineData("-4")]
    public void NoBooking_LeavesTheCompilerAlone(string? cores)
    {
        Assert.Equal("", CscEnvironment(cores));
    }

    [Fact]
    public void Booking_CanBeTurnedOffForOneBuild()
    {
        Assert.Equal("", CscEnvironment("6", "FleetCompilerCap=false"));
    }

    [Fact]
    public void DirectoryBuildProps_ImportsIt()
    {
        var props = File.ReadAllText(RepoFile("Directory.Build.props"));
        Assert.Contains("<Import Project=\"$(MSBuildThisFileDirectory)scripts/fleet-cores.props\" />", props);
    }

    internal static string PwshFleetCores(IDictionary<string, string?> env)
    {
        var script = RepoFile("scripts", "fleet-cores.ps1").Replace("'", "''");
        var (code, output) = Run("pwsh",
            ["-NoProfile", "-NonInteractive", "-Command",
             $". '{script}'; \"args=$((Get-FleetMsBuildArgs) -join ',') xunit=$((Get-FleetXunitSettings) -join ',') pc=$env:DOTNET_PROCESSOR_COUNT\""],
            env);
        Assert.True(code == 0, $"pwsh failed ({code}): {output}");
        return output;
    }

    [Fact]
    public void Script_UnderABooking_HoldsMsBuildXunitAndTheProcessorCountToIt()
    {
        Assert.Equal("args=-m:6 xunit=xUnit.MaxParallelThreads=8 pc=6",
            PwshFleetCores(new Dictionary<string, string?> { ["FLEET_RUN_CORES"] = "6", ["DOTNET_PROCESSOR_COUNT"] = "12" }));
        // Lowered, never raised.
        Assert.Equal("args=-m:6 xunit=xUnit.MaxParallelThreads=8 pc=4",
            PwshFleetCores(new Dictionary<string, string?> { ["FLEET_RUN_CORES"] = "6", ["DOTNET_PROCESSOR_COUNT"] = "4" }));
    }

    [Theory]
    [InlineData("1", "2")]
    [InlineData("4", "8")]
    [InlineData("8", "8")]
    [InlineData("12", "12")] // never fewer than the booking
    public void Script_RunsTwoTestsPerBookedCore_UpToEight(string cores, string threads)
    {
        Assert.StartsWith($"args=-m:{cores} xunit=xUnit.MaxParallelThreads={threads} ",
            PwshFleetCores(new Dictionary<string, string?> { ["FLEET_RUN_CORES"] = cores }));
    }

    [Fact]
    public void Script_WithoutABooking_AddsNothing()
    {
        Assert.Equal("args= xunit= pc=",
            PwshFleetCores(new Dictionary<string, string?>()));
    }
}

/// <summary>
/// The process has one current folder and every PowerShell session in it moves it, so a test running beside
/// <see cref="FleetCoresTests"/> can leave the process in a folder that is gone. Moving the process needs a collection
/// that runs alone.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class FleetCoresFolderTests
{
    [Fact]
    public void A_booking_is_read_the_same_when_the_process_stands_in_a_folder_that_is_gone()
    {
        var before = Environment.CurrentDirectory;
        var gone = TestTemp.CreateSubdirectory("fleet-cores-gone-").FullName;
        try
        {
            Environment.CurrentDirectory = gone;
            if (!OperatingSystem.IsWindows()) Directory.Delete(gone); // Windows keeps a folder a process stands in

            Assert.StartsWith(";DOTNET_PROCESSOR_COUNT=3;", FleetCoresTests.CscEnvironment("6"));
            Assert.StartsWith("args=-m:6 ", FleetCoresTests.PwshFleetCores(new Dictionary<string, string?> { ["FLEET_RUN_CORES"] = "6" }));
        }
        finally
        {
            Environment.CurrentDirectory = before;
            if (Directory.Exists(gone)) Directory.Delete(gone);
        }
    }
}
