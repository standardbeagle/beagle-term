using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Tbl;

/// <summary>
/// The <c>tbl</c> module (src/BeagleTerm.Tbl) in a real PowerShell 7 and, on Windows, a real Windows PowerShell 5.1. bctl is
/// a stand-in that keeps the document it is given and answers what the test wrote down; every document goes through the
/// session server's own check (<see cref="PublishedWidget"/>), so a table it would refuse fails here.
/// </summary>
public sealed class TblModuleTests : IDisposable
{
    private readonly string _dir = TestTemp.CreateSubdirectory("tbl-module-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private string At(string file) => Path.Combine(_dir, file);

    /// <summary>Runs <paramref name="script"/> with the module loaded. <paramref name="replies"/>: what bctl prints.</summary>
    private async Task<string> RunAsync(string shell, string script, string replies = """{"state":"published","window":true}""", bool hold = false)
    {
        await InstallBctlAsync(shell);
        File.WriteAllText(At("replies"), replies + "\n");
        if (hold) File.WriteAllText(At("hold"), "");
        File.Copy(TblShell.Module, At("BeagleTerm.Tbl.dll"), overwrite: true);
        File.WriteAllText(At("tools.path"), _dir);
        return await TblShell.RunAsync(shell,
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", $"$ErrorActionPreference = 'Continue'; Import-Module '{At("BeagleTerm.Tbl.dll")}'; {script}"], "",
            psi => psi.Environment["BEAGLE_PROCESS_ID"] = "p-test");
    }

    private async Task InstallBctlAsync(string shell)
    {
        if (File.Exists(At(CliTool.FileName))) return;
        if (!OperatingSystem.IsWindows())
        {
            File.WriteAllText(At("bctl"), $"""
                #!/bin/sh
                echo "$@" > '{At("args")}'
                if [ -f '{At("deaf")}' ]; then exec sleep 40; fi
                head -n 1 > '{At("doc")}'
                cat '{At("replies")}'
                if [ -f '{At("hold")}' ]; then cat > /dev/null; echo ended > '{At("ended")}'; fi

                """.Replace("\r", ""));
            File.SetUnixFileMode(At("bctl"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return;
        }
        // Windows PowerShell can write a console program; PowerShell 7 cannot.
        var source = $$"""
            using System; using System.IO;
            class P { static void Main(string[] a) {
              string d = AppDomain.CurrentDomain.BaseDirectory;
              File.WriteAllText(d + "args", string.Join(" ", a) + "\n");
              if (File.Exists(d + "deaf")) System.Threading.Thread.Sleep(40000);
              File.WriteAllText(d + "doc", Console.In.ReadLine());
              Console.Out.Write(File.ReadAllText(d + "replies")); Console.Out.Flush();
              if (File.Exists(d + "hold")) { Console.In.ReadToEnd(); File.WriteAllText(d + "ended", "ended"); }
            } }
            """;
        File.WriteAllText(At("bctl.cs"), source);
        var said = await TblShell.RunAsync("powershell", ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
            $"Add-Type -TypeDefinition ([IO.File]::ReadAllText('{At("bctl.cs")}')) -OutputAssembly '{At("bctl.exe")}' -OutputType ConsoleApplication"], "");
        Assert.True(File.Exists(At("bctl.exe")), said);
    }

    /// <summary>What was sent, after the session server's check.</summary>
    private JsonElement Document(string said = "")
    {
        Assert.True(File.Exists(At("doc")), said);
        var text = File.ReadAllText(At("doc")).TrimStart('\uFEFF');
        Assert.True(text.TrimEnd().All(c => c is >= ' ' and <= '~'), "the document must be plain ASCII");
        var outcome = PublishedWidget.Sanitize(JsonDocument.Parse(text).RootElement);
        Assert.True(outcome.Error is null, outcome.Error);
        return JsonDocument.Parse(text).RootElement;
    }

    private static string[] Labels(JsonElement doc) => doc.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("label").GetString()!).ToArray();
    private static JsonElement[] Rows(JsonElement doc) => doc.GetProperty("rows").EnumerateArray().ToArray();
    private static string Caption(JsonElement doc) => doc.TryGetProperty("caption", out var c) ? c.GetString()! : "";

    [SkippableTheory]
    [MemberData(nameof(TblShell.All), MemberType = typeof(TblShell))]
    public async Task ATypeWithATableViewGetsItsColumns(string shell)
    {
        var said = await RunAsync(shell, "Get-Process -Id $PID | tbl");
        var doc = Document(said);
        Assert.Contains("ProcessName", Labels(doc));
        Assert.Contains("Id", Labels(doc));
        Assert.InRange(Labels(doc).Length, 5, 8);
        Assert.StartsWith("Get-Process ", doc.GetProperty("title").GetString());
        Assert.Equal("widget publish tbl --json - --prompt", File.ReadAllText(At("args")).Trim());
        var memory = Rows(doc)[0].GetProperty("sort");
        Assert.True(memory.EnumerateObject().Any(p => p.Value.GetDouble() > 0), "worded numbers sort as numbers");
    }

    [SkippableTheory]
    [MemberData(nameof(TblShell.All), MemberType = typeof(TblShell))]
    public async Task PropertiesPlainValuesAndDictionariesAreTables(string shell)
    {
        await RunAsync(shell, """[pscustomobject]@{ Name = "a$([char]27)[31mb"; N = 12; When = [datetime]'2026-01-02'; Big = 1.5; List = 1..6 } | tbl -Title 'My <b>things</b>'""");
        var doc = Document();
        Assert.Equal(["Name", "N", "When", "Big", "List"], Labels(doc));
        Assert.Equal("My <b>things</b>", doc.GetProperty("title").GetString());
        var cells = Rows(doc)[0].GetProperty("cells");
        Assert.Equal("ab", cells.GetProperty("c0").GetString());
        Assert.Equal(12, cells.GetProperty("c1").GetInt32());
        Assert.Equal("{1, 2, 3, 4, \u2026}", cells.GetProperty("c4").GetString());
        Assert.Equal(["c2", "c3"], Rows(doc)[0].GetProperty("sort").EnumerateObject().Select(p => p.Name));
        Assert.Equal("right", doc.GetProperty("columns")[1].GetProperty("align").GetString());

        await RunAsync(shell, "'x', 'y' | tbl");
        Assert.Equal(["Value"], Labels(Document()));
        Assert.Equal(2, Rows(Document()).Length);

        await RunAsync(shell, "@{ one = 1; two = 2 } | tbl");
        Assert.Contains("Value", Labels(Document()));
        Assert.Equal(2, Rows(Document()).Length);
    }

    [SkippableFact]
    public async Task ArgumentsOfTheCommandStayInTheSession()
    {
        await RunAsync("pwsh", "Write-Output 'hunter2' | Select-Object Length | tbl");
        Assert.DoesNotContain("hunter2", File.ReadAllText(At("doc")));
        Assert.DoesNotContain("hunter2", File.ReadAllText(At("args")));
    }

    [SkippableTheory]
    [InlineData("mytool --password=hunter2 | tbl", "mytool")]
    [InlineData("mytool -Password 'abc;hunter2 x' | tbl", "mytool")]
    [InlineData("mytool \"a | hunter2 (hunter2\" | Select-Object Length | tbl", "mytool")]
    [InlineData("$x = @(mytool { hunter2 } | tbl)", "mytool")]
    [InlineData("'hunter2' | tbl", "Table")]
    [InlineData("mytool -Password `\nhunter2 | tbl", "Table")] // PowerShell passes on the second line alone
    public async Task ATitleIsTheCommandsNameOnly(string command, string name)
    {
        var said = await RunAsync("pwsh", "function mytool { 1 }; " + command);
        Assert.Equal(name + " \u00b7 from your prompt", Document(said).GetProperty("title").GetString());
        Assert.DoesNotContain("hunter2", File.ReadAllText(At("args")));
    }

    [SkippableTheory]
    [MemberData(nameof(TblShell.All), MemberType = typeof(TblShell))]
    public async Task WhatIsCutIsSaid(string shell)
    {
        var said = await RunAsync(shell, "1..1200 | ForEach-Object { [pscustomobject]@{ I = $_ } } | tbl");
        Assert.Equal(PublishedWidget.MaxRows, Rows(Document(said)).Length);
        Assert.Contains("500", Caption(Document()));
        Assert.Contains("200 rows", Caption(Document())); // 1,200 or 1 200, by the culture

        await RunAsync(shell, "$h = [ordered]@{}; 1..40 | ForEach-Object { $h[\"P$_\"] = $_ }; $h.P1 = 'x' * 900; [pscustomobject]$h | tbl");
        Assert.Equal(PublishedWidget.MaxColumns, Labels(Document()).Length);
        Assert.Contains("24 of 40 columns", Caption(Document()));
        Assert.Contains("1 long value", Caption(Document()));

        await RunAsync(shell, "1..500 | ForEach-Object { [pscustomobject]@{ A = '\u20ac' * 400; B = \"$_\" } } | tbl".Replace("'\u20ac'", "[string][char]0x20ac"));
        var doc = Document();
        Assert.InRange(Rows(doc).Length, 50, 499);
        Assert.Contains($"Showing the first {Rows(doc).Length} of 500 rows", Caption(doc));
        Assert.True(File.ReadAllText(At("doc")).Length <= 240 * 1024);
    }

    [SkippableTheory]
    [MemberData(nameof(TblShell.All), MemberType = typeof(TblShell))]
    public async Task PassThruReturnsTheOriginalObjects(string shell)
    {
        var said = await RunAsync(shell,
            "$all = 'a','b','c' | ForEach-Object { [pscustomobject]@{ Name = $_ } }; $got = @($all | tbl -PassThru); 'GOT=' + ($got.Name -join ',') + ' SAME=' + [object]::ReferenceEquals($got[1], $all[2])",
            "{\"state\":\"waiting\",\"window\":true}\n{\"state\":\"returned\",\"rows\":[\"0\",\"2\",\"99\",\"x\"]}");
        Assert.Contains("GOT=a,c SAME=True", said);
        Assert.Equal("widget pick tbl", File.ReadAllText(At("args")).Trim());
    }

    [SkippableTheory]
    [InlineData("""{"state":"closed","reason":"dismissed"}""", "The table was closed")]
    [InlineData("""{"state":"gone","reason":"restarted"}""", "session server restarted")]
    [InlineData("""{"state":"refused","reason":"no-window","message":"no window is open"}""", "no window is open")]
    [InlineData("", "Could not show the table")]
    public async Task AWaitThatEndsWithoutRowsReturnsNothingAndSaysWhy(string reply, string why)
    {
        var said = await RunAsync("pwsh", "$got = @(1, 2 | tbl -PassThru); 'GOT=' + $got.Count", "{\"state\":\"waiting\",\"window\":true}\n" + reply);
        Assert.Contains("GOT=0", said);
        Assert.Contains(why, said);
    }

    [SkippableTheory]
    [MemberData(nameof(TblShell.All), MemberType = typeof(TblShell))]
    public async Task StoppingThePipelineEndsTheWaitAndTellsBctl(string shell)
    {
        // What Ctrl+C does: the pipeline is stopped from another thread. bctl would hold its answer forever.
        var said = await RunAsync(shell, $$"""
            $ps = [powershell]::Create(); $null = $ps.AddScript("Import-Module '{{At("BeagleTerm.Tbl.dll")}}'; 1, 2 | Show-BeagleTable -PassThru")
            $run = $ps.BeginInvoke(); while (-not (Test-Path '{{At("args")}}')) { Start-Sleep -Milliseconds 50 }; Start-Sleep -Milliseconds 300
            $ps.Stop(); 'STATE=' + $ps.InvocationStateInfo.State
            for ($i = 0; $i -lt 100 -and -not (Test-Path '{{At("ended")}}'); $i++) { Start-Sleep -Milliseconds 100 }
            'TOLD=' + (Test-Path '{{At("ended")}}')
            """, """{"state":"waiting","window":true}""", hold: true);
        Assert.Contains("STATE=Stopped", said);
        Assert.Contains("TOLD=True", said);
    }

    [SkippableTheory]
    [MemberData(nameof(TblShell.All), MemberType = typeof(TblShell))]
    public async Task StoppingThePipelineDoesNotWaitForABctlThatReadsNothing(string shell)
    {
        // bctl reaches the session server before it reads, and the table is larger than what a pipe holds.
        File.WriteAllText(At("deaf"), "");
        var said = await RunAsync(shell, $$"""
            $ps = [powershell]::Create(); $null = $ps.AddScript("Import-Module '{{At("BeagleTerm.Tbl.dll")}}'; 1..500 | ForEach-Object { [pscustomobject]@{ A = 'x' * 400 } } | Show-BeagleTable")
            $run = $ps.BeginInvoke(); while (-not (Test-Path '{{At("args")}}')) { Start-Sleep -Milliseconds 50 }; Start-Sleep -Milliseconds 300
            $clock = [Diagnostics.Stopwatch]::StartNew(); $ps.Stop()
            'STATE=' + $ps.InvocationStateInfo.State + ' SOON=' + ($clock.Elapsed.TotalSeconds -lt 20)
            """);
        Assert.Contains("STATE=Stopped SOON=True", said);
        Assert.False(File.Exists(At("doc")));
    }

    [SkippableFact]
    public async Task ItSaysWhatItCannotShow()
    {
        Assert.Contains("No output to show", await RunAsync("pwsh", "$null | tbl"));
        Assert.Contains("Replace the formatting command with tbl", await RunAsync("pwsh", "Get-Date | Format-Table | tbl"));
        Assert.Contains("only in a BeagleTerm terminal", await RunAsync("pwsh", "$env:BEAGLE_PROCESS_ID = $null; 1 | tbl"));
        Assert.False(File.Exists(At("doc")));
        Assert.Contains("No BeagleTerm window is open", await RunAsync("pwsh", "1 | tbl", """{"state":"published","window":false}"""));
    }

    /// <summary>What the prompt waits for the module. Reported, not asserted: run with Category=Perf.</summary>
    [SkippableTheory, Trait("Category", "Perf")]
    [MemberData(nameof(TblShell.All), MemberType = typeof(TblShell))]
    public async Task PromptStartCost(string shell)
    {
        await InstallBctlAsync(shell);
        Directory.CreateDirectory(At("tbl"));
        File.Copy(TblShell.Module, At(Path.Combine("tbl", "BeagleTerm.Tbl.dll")));
        var root = At("copies");
        var copy = SessionServer.PromptTable.Prepare(root, _dir)!;
        string[] with = ["-NoLogo", "-NoProfile", "-NoExit", "-Command", SessionServer.PromptTable.Script(copy, root, OperatingSystem.IsWindows())];
        string[] nothing = ["-NoLogo", "-NoProfile", "-NoExit", "-Command", "$null"];
        string[] plain = ["-NoLogo", "-NoProfile"];
        var times = new List<double>[] { [], [], [] };
        for (var i = 0; i < 16; i++)
            foreach (var (n, args) in new[] { (0, plain), (1, nothing), (2, with) })
            {
                var sw = Stopwatch.StartNew();
                await TblShell.RunAsync(shell, args, "exit\n");
                if (i > 0) times[n].Add(sw.Elapsed.TotalMilliseconds);
            }
        string Of(int n) { times[n].Sort(); return $"median {times[n][7]:0} ms (min {times[n][0]:0}, max {times[n][^1]:0})"; }
        Console.WriteLine($"TBL-START {shell}: plain {Of(0)}; -NoExit -Command $null {Of(1)}; with tbl {Of(2)}");
    }
}
