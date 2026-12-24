using System.Diagnostics;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>The reader behind the daemon's once-a-second look at the host's processes.</summary>
public class ProcFileTests
{
    [Fact]
    public void Of_ReadsThisProcess_AsTheKernelLinesSay()
    {
        if (!OperatingSystem.IsLinux()) return;
        var stat = ProcStat.Of(Environment.ProcessId)!.Value;

        var text = File.ReadAllText($"/proc/{Environment.ProcessId}/stat");
        var fields = text[(text.LastIndexOf(')') + 2)..].Split(' ');
        Assert.Equal(int.Parse(fields[1]), stat.ParentPid);
        Assert.Equal(int.Parse(fields[2]), stat.Group);
        Assert.Equal(long.Parse(fields[19]), stat.Start);
        Assert.True(stat.RssPages > 0);
        Assert.Contains(Environment.ProcessId, ProcFile.Pids("/proc"));
    }

    [Fact]
    public async Task AProcessThatHasGone_IsNoStat_AndNoException()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var p = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("true"))
            { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory })!;
        var pid = p.Id;
        await p.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);

        Assert.Equal(-1, ProcFile.Read("/proc", pid, "stat"u8, new byte[ProcFile.StatBytes]));
        Assert.Null(ProcStat.Of(pid));
        Assert.Null(ProcStat.Of(0));
        Assert.Null(ProcStat.Of(-1));
    }

    [Fact]
    public void Read_StopsAtTheBuffer_AndRefusesAPathThatDoesNotFit()
    {
        if (!OperatingSystem.IsLinux()) return;
        Span<byte> small = stackalloc byte[4];
        Assert.Equal(4, ProcFile.Read("/proc", Environment.ProcessId, "stat"u8, small));
        Assert.Equal(-1, ProcFile.Read("/" + new string('a', 600), 1, "stat"u8, small));
    }

    [Theory]
    [InlineData("")]
    [InlineData("42 (x")]
    [InlineData("42 (x) S 3 1 1 0 -1 0 0 0 0 0 1 2")]                                   // cut short
    [InlineData("42 (x) S me 1 1 0 -1 0 0 0 0 0 1 2 3 4 20 0 1 0 999 0 5")]              // a parent that is no number
    public void Parse_RefusesWhatIsNotAWholeLine(string line) => Assert.Null(ProcStat.Parse(Encoding.UTF8.GetBytes(line)));

    [Fact]
    public void Parse_KeepsAProcessesOwnTimeApartFromItsChildrens()
    {
        var stat = ProcStat.Parse("42 (a) b) R 7 8 9 0 -1 0 0 0 0 0 10 5 300 -1 20 0 1 0 999 4096 77 0"u8)!.Value;
        Assert.Equal(new ProcStat('R', 7, 8, 15, 300, 999, 77), stat);
    }
}
