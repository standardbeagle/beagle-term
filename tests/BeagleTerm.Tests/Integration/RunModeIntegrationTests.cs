using System.Diagnostics;
using System.Text.Json;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests that invoke the session server binary in --run mode
/// and verify structured JSON output from PowerShell script execution.
/// </summary>
[Trait("Category", "Integration")]
public class RunModeIntegrationTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string SessionServerDll = Path.Combine(
        AppContext.BaseDirectory, "BeagleTerm.SessionServer.dll");
    private static readonly string FixturesDir = Path.Combine(
        ProjectRoot, "tests", "BeagleTerm.Tests", "Fixtures", "WslScripts");
    private static readonly TimeSpan RunTimeout = TestTimeouts.Hang;

    private static string FindProjectRoot()
    {
        // Walk up from the test assembly location to find the solution root
        var dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir, "BeagleTerm.sln")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new InvalidOperationException(
            "Could not find solution root (BeagleTerm.sln) from " + AppContext.BaseDirectory);
    }

    /// <summary>
    /// Runs the session server in --run --json mode and returns
    /// the parsed JSON lines from stdout along with the process exit code.
    /// </summary>
    private static async Task<(List<JsonElement> Lines, int ExitCode, string Stderr)> RunSessionServerAsync(
        string scriptPath)
    {
        if (!File.Exists(SessionServerDll))
            throw new FileNotFoundException("Session server test output was not built", SessionServerDll);

        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            WorkingDirectory = AppContext.BaseDirectory,
            FileName = BeagleTerm.Utilities.LaunchDirectory.Program("dotnet"),
            ArgumentList = { SessionServerDll, "--run", scriptPath, "--json" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        process.Start();

        // Read stdout and stderr concurrently to avoid deadlocks
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var exitTask = process.WaitForExitAsync();

        if (await Task.WhenAny(exitTask, Task.Delay(RunTimeout)) != exitTask)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Process exited between timeout detection and kill.
            }

            await process.WaitForExitAsync();
            throw new TimeoutException(
                $"Session server --run did not exit within {RunTimeout.TotalSeconds:N0}s for {scriptPath}");
        }

        await exitTask;
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        var lines = new List<JsonElement>();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            // Runtime diagnostics can share stdout; skip non-JSON lines.
            if (!trimmed.StartsWith("{") && !trimmed.StartsWith("[")) continue;

            using var doc = JsonDocument.Parse(trimmed);
            lines.Add(doc.RootElement.Clone());
        }

        return (lines, process.ExitCode, stderr);
    }

    [Fact]
    public async Task RunMode_BasicScript_ProducesOutput()
    {
        var scriptPath = Path.Combine(FixturesDir, "Test-BasicOutput.ps1");

        var (lines, exitCode, _) = await RunSessionServerAsync(scriptPath);

        Assert.Equal(0, exitCode);
        Assert.NotEmpty(lines);

        // Verify output lines contain expected content
        var outputLines = lines
            .Where(l => l.GetProperty("type").GetString() == "output")
            .Select(l => l.GetProperty("content").GetString())
            .ToList();

        Assert.Contains(outputLines, c => c == "OUTPUT:hello-basic");
        Assert.Contains(outputLines, c => c == "OUTPUT:second-line");
        Assert.Contains(outputLines, c => c == "42");
        Assert.Contains(outputLines, c => c == "3.14");

        // Verify streams are correctly tagged
        var warningLines = lines
            .Where(l => l.GetProperty("type").GetString() == "output"
                     && l.GetProperty("stream").GetString() == "warning")
            .Select(l => l.GetProperty("content").GetString())
            .ToList();

        Assert.Contains(warningLines, c => c!.Contains("WARN:expected-warning"));

        // Verify complete line
        var completeLine = lines.Single(l => l.GetProperty("type").GetString() == "complete");
        Assert.Equal(0, completeLine.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task RunMode_PsObjects_ProducesObjectData()
    {
        var scriptPath = Path.Combine(FixturesDir, "Test-ObjectPipeline.ps1");

        var (lines, exitCode, _) = await RunSessionServerAsync(scriptPath);

        Assert.Equal(0, exitCode);
        Assert.NotEmpty(lines);

        // Verify object lines are present
        var objectLines = lines
            .Where(l => l.GetProperty("type").GetString() == "object")
            .ToList();

        Assert.NotEmpty(objectLines);

        // Verify PSCustomObject with known properties
        var customObj = objectLines.FirstOrDefault(l =>
            l.GetProperty("typeName").GetString() == "System.Management.Automation.PSCustomObject"
            && l.GetProperty("properties").TryGetProperty("Label", out var label)
            && label.GetString() == "test-object");

        Assert.NotEqual(default, customObj);
        Assert.Equal(100, customObj.GetProperty("properties").GetProperty("Value").GetInt32());
        Assert.True(customObj.GetProperty("properties").GetProperty("Active").GetBoolean());

        // Verify file info objects from Get-ChildItem
        var fileObjs = objectLines
            .Where(l => l.GetProperty("typeName").GetString() == "Selected.System.IO.FileInfo")
            .ToList();

        Assert.NotEmpty(fileObjs);
        Assert.All(fileObjs, f =>
        {
            Assert.True(f.GetProperty("properties").TryGetProperty("Name", out _));
            Assert.True(f.GetProperty("properties").TryGetProperty("Length", out _));
        });

        // Verify complete line
        var completeLine = lines.Single(l => l.GetProperty("type").GetString() == "complete");
        Assert.Equal(0, completeLine.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task RunMode_AScriptKnowsItsOwnFolder_AndFindsTheFileBesideIt()
    {
        using var dir = TestTempDir.Create("run mode");
        var script = dir.File("it's Andy\u2019s.ps1");
        File.WriteAllText(dir.File("beside.ps1"), "'BESIDE:' + (20 + 22)");
        File.WriteAllText(script, "'ROOT:' + $PSScriptRoot\n'FILE:' + (Split-Path -Leaf $PSCommandPath)\n. (Join-Path $PSScriptRoot 'beside.ps1')\n");

        var (lines, exitCode, _) = await RunSessionServerAsync(script);

        var output = lines.Where(l => l.GetProperty("type").GetString() == "output").Select(l => l.GetProperty("content").GetString()).ToList();
        Assert.Contains("ROOT:" + Path.GetDirectoryName(script), output);
        Assert.Contains("FILE:" + Path.GetFileName(script), output);
        Assert.Contains("BESIDE:42", output);
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task RunMode_NonexistentScript_ReturnsExitCode2()
    {
        var scriptPath = "/nonexistent/path/to/script.ps1";

        var (lines, exitCode, stderr) = await RunSessionServerAsync(scriptPath);

        Assert.Equal(2, exitCode);

        // Nonexistent file produces stderr message, no JSON output
        Assert.Empty(lines);
        Assert.Contains("File not found", stderr);
    }

    [Fact]
    public async Task RunMode_ScriptError_ReturnsExitCode1()
    {
        var scriptPath = Path.Combine(FixturesDir, "Test-ErrorHandling.ps1");

        var (lines, exitCode, _) = await RunSessionServerAsync(scriptPath);

        Assert.Equal(1, exitCode);
        Assert.NotEmpty(lines);

        // Verify error lines are present
        var errorLines = lines
            .Where(l => l.GetProperty("type").GetString() == "error")
            .Select(l => l.GetProperty("message").GetString())
            .ToList();

        Assert.NotEmpty(errorLines);
        Assert.Contains(errorLines, m => m!.Contains("non-terminating-error"));

        // Verify script continued after non-terminating error
        var outputLines = lines
            .Where(l => l.GetProperty("type").GetString() == "output")
            .Select(l => l.GetProperty("content").GetString())
            .ToList();

        Assert.Contains(outputLines, c => c == "OUTPUT:after-non-terminating");
        Assert.Contains(outputLines, c => c == "OUTPUT:script-completed");

        // Verify complete line indicates failure
        var completeLine = lines.Single(l => l.GetProperty("type").GetString() == "complete");
        Assert.Equal(1, completeLine.GetProperty("exitCode").GetInt32());
    }
}
