using System.Diagnostics;
using Xunit;
using BeagleTerm.PowerShell.Process;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.PowerShell.ProcessTests;

[Trait("Category", "Process")]
public class ProcessServiceTests
{
    private readonly ProcessService _sut = new();

    // ---- ProcessEntry/ProcessResource record tests ----

    [Fact]
    public void ProcessEntry_CanBeCreated()
    {
        var entry = new ProcessEntry
        {
            Id = 42,
            Name = "test-proc",
            CommandLine = "/usr/bin/test --flag",
            ExecutablePath = "/usr/bin/test",
            User = "testuser",
            Status = ProcessStatus.Running,
            StartTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Uptime = TimeSpan.FromHours(2),
            Priority = 8,
            ParentId = 1,
            SessionId = 0,
            Resource = new ProcessResource
            {
                CpuPercent = 12.5,
                CpuTime = TimeSpan.FromSeconds(30),
                MemoryResident = 1024 * 1024 * 50,
                HandleCount = 100,
                ThreadCount = 4,
            },
        };

        Assert.Equal(42, entry.Id);
        Assert.Equal("test-proc", entry.Name);
        Assert.Equal("/usr/bin/test --flag", entry.CommandLine);
        Assert.Equal("/usr/bin/test", entry.ExecutablePath);
        Assert.Equal("testuser", entry.User);
        Assert.Equal(ProcessStatus.Running, entry.Status);
        Assert.Equal(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), entry.StartTime);
        Assert.Equal(TimeSpan.FromHours(2), entry.Uptime);
        Assert.Equal(8, entry.Priority);
        Assert.Equal(1, entry.ParentId);
        Assert.Equal(0, entry.SessionId);
        Assert.Equal(12.5, entry.Resource.CpuPercent);
        Assert.Equal(100, entry.Resource.HandleCount);
        Assert.Equal(4, entry.Resource.ThreadCount);
    }

    [Fact]
    public void ProcessResource_DefaultValues()
    {
        var resource = new ProcessResource();

        Assert.Equal(0, resource.CpuPercent);
        Assert.Equal(TimeSpan.Zero, resource.CpuTime);
        Assert.Equal(TimeSpan.Zero, resource.CpuUserTime);
        Assert.Equal(TimeSpan.Zero, resource.CpuKernelTime);
        Assert.Equal(0, resource.MemoryResident);
        Assert.Equal(0, resource.MemoryVirtual);
        Assert.Equal(0, resource.MemoryPrivate);
        Assert.Equal(0, resource.MemoryPercent);
        Assert.Equal(0, resource.IoReadBytes);
        Assert.Equal(0, resource.IoWriteBytes);
        Assert.Equal(0, resource.HandleCount);
        Assert.Equal(0, resource.ThreadCount);
    }

    [Fact]
    public void ProcessThreadInfo_CanBeCreated()
    {
        var thread = new ProcessThreadInfo
        {
            Id = 1234,
            Name = "worker-1",
            State = "Running",
            CpuPercent = 5.2,
            CpuTime = TimeSpan.FromMilliseconds(500),
            Priority = 10,
            WaitReason = null,
        };

        Assert.Equal(1234, thread.Id);
        Assert.Equal("worker-1", thread.Name);
        Assert.Equal("Running", thread.State);
        Assert.Equal(5.2, thread.CpuPercent);
        Assert.Equal(TimeSpan.FromMilliseconds(500), thread.CpuTime);
        Assert.Equal(10, thread.Priority);
        Assert.Null(thread.WaitReason);
    }

    [Fact]
    public void ProcessConnection_CanBeCreated()
    {
        var conn = new ProcessConnection
        {
            Protocol = "tcp",
            LocalAddress = "127.0.0.1",
            LocalPort = 8080,
            RemoteAddress = "10.0.0.5",
            RemotePort = 443,
            State = "ESTABLISHED",
        };

        Assert.Equal("tcp", conn.Protocol);
        Assert.Equal("127.0.0.1", conn.LocalAddress);
        Assert.Equal(8080, conn.LocalPort);
        Assert.Equal("10.0.0.5", conn.RemoteAddress);
        Assert.Equal(443, conn.RemotePort);
        Assert.Equal("ESTABLISHED", conn.State);
    }

    // ---- GetProcessesAsync tests ----

    [Fact]
    public async Task GetProcesses_ReturnsProcesses()
    {
        var results = await _sut.GetProcessesAsync();

        Assert.NotEmpty(results);
    }

    [Fact]
    public async Task GetProcesses_ContainsCurrentProcess()
    {
        var currentPid = Environment.ProcessId;

        var results = await _sut.GetProcessesAsync(id: currentPid);

        var self = Assert.Single(results);
        Assert.Equal(currentPid, self.Id);
    }

    [Fact]
    public async Task GetProcesses_FilterByName()
    {
        var currentName = System.Diagnostics.Process.GetCurrentProcess().ProcessName;

        var results = await _sut.GetProcessesAsync(name: currentName);

        Assert.NotEmpty(results);
        Assert.All(results, r =>
            Assert.Contains(currentName, r.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetProcesses_FilterById()
    {
        var currentPid = Environment.ProcessId;

        var results = await _sut.GetProcessesAsync(id: currentPid);

        Assert.Single(results);
        Assert.Equal(currentPid, results[0].Id);
    }

    [Fact]
    public async Task GetProcesses_SortByName()
    {
        var results = await _sut.GetProcessesAsync(sort: ProcessSortField.Name);

        Assert.NotEmpty(results);
        for (var i = 1; i < results.Length; i++)
        {
            Assert.True(
                string.Compare(results[i - 1].Name, results[i].Name, StringComparison.OrdinalIgnoreCase) <= 0,
                $"Expected '{results[i - 1].Name}' <= '{results[i].Name}'");
        }
    }

    [Fact]
    public async Task GetProcesses_SortByMemory()
    {
        var results = await _sut.GetProcessesAsync(sort: ProcessSortField.Memory);

        Assert.NotEmpty(results);
        for (var i = 1; i < results.Length; i++)
        {
            Assert.True(
                results[i - 1].Resource.MemoryResident <= results[i].Resource.MemoryResident,
                $"Expected {results[i - 1].Resource.MemoryResident} <= {results[i].Resource.MemoryResident}");
        }
    }

    [Fact]
    public async Task GetProcesses_SortById()
    {
        var results = await _sut.GetProcessesAsync(sort: ProcessSortField.Id);

        Assert.NotEmpty(results);
        for (var i = 1; i < results.Length; i++)
        {
            Assert.True(results[i - 1].Id <= results[i].Id,
                $"Expected PID {results[i - 1].Id} <= {results[i].Id}");
        }
    }

    [Fact]
    public async Task GetProcesses_TopN()
    {
        var results = await _sut.GetProcessesAsync(top: 5);

        Assert.True(results.Length <= 5, $"Expected <= 5 results, got {results.Length}");
        Assert.NotEmpty(results);
    }

    [Fact]
    public async Task GetProcesses_WithThreads()
    {
        var currentPid = Environment.ProcessId;

        var results = await _sut.GetProcessesAsync(id: currentPid, threads: true);

        var self = Assert.Single(results);
        Assert.NotNull(self.Threads);
        Assert.NotEmpty(self.Threads);
    }

    [Fact]
    public async Task GetProcesses_WithoutThreads()
    {
        var currentPid = Environment.ProcessId;

        var results = await _sut.GetProcessesAsync(id: currentPid, threads: false);

        var self = Assert.Single(results);
        Assert.Null(self.Threads);
    }

    [Fact]
    public async Task GetProcesses_DescendingSort()
    {
        var results = await _sut.GetProcessesAsync(sort: ProcessSortField.Id, descending: true);

        Assert.NotEmpty(results);
        for (var i = 1; i < results.Length; i++)
        {
            Assert.True(results[i - 1].Id >= results[i].Id,
                $"Expected PID {results[i - 1].Id} >= {results[i].Id}");
        }
    }

    [Fact]
    public async Task GetProcesses_HasResourceData()
    {
        var currentPid = Environment.ProcessId;

        var results = await _sut.GetProcessesAsync(id: currentPid);

        var self = Assert.Single(results);
        Assert.True(self.Resource.MemoryResident > 0,
            $"Expected WorkingSet > 0, got {self.Resource.MemoryResident}");
    }

    // ---- GetProcessTreeAsync tests ----

    [Fact]
    public async Task GetProcessTree_ReturnsTree()
    {
        var results = await _sut.GetProcessTreeAsync();

        Assert.NotEmpty(results);
        // At least one root should exist; some may have children
        Assert.All(results, r => Assert.True(r.TreeDepth == 0));
    }

    [Fact]
    public async Task GetProcessTree_WithDepthLimit()
    {
        var results = await _sut.GetProcessTreeAsync(depth: 1);

        Assert.NotEmpty(results);
        // Depth-limited: children at depth 1 should have no children of their own
        foreach (var root in results)
        {
            if (root.Children is null) continue;
            foreach (var child in root.Children)
            {
                Assert.Null(child.Children);
            }
        }
    }

    [Fact]
    public async Task GetProcessTree_FromRoot()
    {
        var currentPid = Environment.ProcessId;

        var results = await _sut.GetProcessTreeAsync(rootPid: currentPid);

        Assert.NotEmpty(results);
        Assert.Equal(currentPid, results[0].Id);
        Assert.Equal(0, results[0].TreeDepth);
    }

    // ---- ProcessSortField/ProcessStatus enum tests ----

    [Fact]
    public void ProcessSortField_AllValues()
    {
        var values = Enum.GetValues<ProcessSortField>();

        Assert.Contains(ProcessSortField.Name, values);
        Assert.Contains(ProcessSortField.Cpu, values);
        Assert.Contains(ProcessSortField.Memory, values);
        Assert.Contains(ProcessSortField.Threads, values);
        Assert.Contains(ProcessSortField.Handles, values);
        Assert.Contains(ProcessSortField.StartTime, values);
        Assert.Contains(ProcessSortField.Id, values);
        Assert.Equal(7, values.Length);
    }

    [Fact]
    public void ProcessStatus_AllValues()
    {
        var values = Enum.GetValues<ProcessStatus>();

        Assert.Contains(ProcessStatus.Running, values);
        Assert.Contains(ProcessStatus.Sleeping, values);
        Assert.Contains(ProcessStatus.Stopped, values);
        Assert.Contains(ProcessStatus.Zombie, values);
        Assert.Contains(ProcessStatus.Idle, values);
        Assert.Contains(ProcessStatus.Unknown, values);
        Assert.Equal(6, values.Length);
    }

    // ---- StopProcessAsync tests ----

    [Fact]
    public async Task StopProcess_NonExistentPid_ReturnsFalse()
    {
        // Use a PID that almost certainly doesn't exist
        var result = await _sut.StopProcessAsync(int.MaxValue);

        Assert.False(result);
    }

    // ---- ProcessEntry record features ----

    [Fact]
    public void ProcessEntry_WithExpression_CreatesModifiedCopy()
    {
        var original = new ProcessEntry
        {
            Id = 1,
            Name = "original",
        };

        var modified = original with { Name = "modified" };

        Assert.Equal("original", original.Name);
        Assert.Equal("modified", modified.Name);
        Assert.Equal(1, modified.Id);
    }

    [Fact]
    public void ProcessEntry_Children_DefaultsToNull()
    {
        var entry = new ProcessEntry
        {
            Id = 1,
            Name = "test",
        };

        Assert.Null(entry.Children);
        Assert.Equal(0, entry.TreeDepth);
    }

    /// <summary>
    /// A graceful stop on Unix delivers SIGTERM. It called CloseMainWindow — nothing, without a
    /// window — waited out its timeout and SIGKILLed, so no program ever got to shut down.
    /// The process here exits 7 from its TERM trap; a SIGKILL ends it with 137.
    /// </summary>
    [SkippableFact]
    public async Task StopProcess_Graceful_OnUnix_SendsSigterm()
    {
        Skip.If(OperatingSystem.IsWindows(), "SIGTERM is Unix");
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("sh")) { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, RedirectStandardOutput = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("trap 'exit 7' TERM; echo ready; while :; do sleep 0.1; done");
        using var proc = Process.Start(psi)!;
        Assert.Equal("ready", await proc.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang));

        var stopped = await _sut.StopProcessAsync(proc.Id, graceful: true, timeoutSeconds: 10)
            .WaitAsync(TestTimeouts.Hang);

        Assert.True(stopped);
        await proc.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(7, proc.ExitCode);
    }
}
