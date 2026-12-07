using System.Text;
using System.Text.Json;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer.RunspaceHost;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.RunspaceHosting;

/// <summary>
/// The runspace host's pure parts (docs/design/live-upgrade.md §11): the event ring a resuming daemon
/// reads from, the JSON normalisation that keeps redaction working on what crosses the pipe, the pipe
/// name, the HTML redaction of a render made where no secrets are held, and the content-addressed copy.
/// </summary>
public sealed class RunspaceHostUnitTests
{
    private static byte[] Frame(long seq, int size = 8) => Encoding.ASCII.GetBytes(seq.ToString().PadRight(size, '.'));

    [Fact]
    public void Ring_ReadsFromAnySeq_InOrder_AndSaysWhereToContinue()
    {
        var ring = new RunspaceEventRing();
        for (var i = 0; i < 5; i++) ring.Append(seq => Frame(seq));

        Assert.Equal(1, ring.FirstSeq);
        Assert.Equal(6, ring.NextSeq);
        var (frames, next, lost) = ring.Read(3);
        Assert.Null(lost);
        Assert.Equal(6, next);
        Assert.Equal(["3.......", "4.......", "5......."], frames.Select(f => Encoding.ASCII.GetString(f)));

        var (none, same, _) = ring.Read(6);
        Assert.Empty(none);
        Assert.Equal(6, same);
    }

    [Fact]
    public void Ring_PastItsBound_DropsTheOldest_AndReportsTheGapToALateReader()
    {
        var ring = new RunspaceEventRing(maxBytes: 32); // four 8-byte frames
        for (var i = 0; i < 10; i++) ring.Append(seq => Frame(seq));

        Assert.True(ring.Bytes <= 32);
        Assert.Equal(7, ring.FirstSeq);
        var (frames, next, lost) = ring.Read(2);
        Assert.Equal((2L, 7L), lost);
        Assert.Equal(4, frames.Count);
        Assert.Equal(11, next);
    }

    [Fact]
    public void Ring_KeepsTheNewestFrame_EvenWhenItAloneIsOverTheBound()
    {
        var ring = new RunspaceEventRing(maxBytes: 4);
        ring.Append(seq => Frame(seq, 100));
        Assert.Single(ring.Read(1).Frames);
    }

    [Fact]
    public void Ring_ReadIsBoundedPerCall()
    {
        var ring = new RunspaceEventRing();
        for (var i = 0; i < 10; i++) ring.Append(seq => Frame(seq));
        var (frames, next, _) = ring.Read(1, max: 3);
        Assert.Equal(3, frames.Count);
        Assert.Equal(4, next);
    }

    [Fact]
    public async Task Ring_WaitCompletesOnTheNextAppend()
    {
        var ring = new RunspaceEventRing();
        long firstSeq = ring.NextSeq; // a sequence number, not a timeout
        var wait = ring.WaitAsync(firstSeq, CancellationToken.None);
        Assert.False(wait.IsCompleted);
        ring.Append(seq => Frame(seq));
        await wait.WaitAsync(TestTimeouts.Hang);
        var again = ring.WaitAsync(firstSeq, CancellationToken.None);
        Assert.True(again.IsCompleted); // already past
    }

    [Fact]
    public void PlainJson_LeavesNoJsonElementForRedactionToMiss()
    {
        var element = JsonSerializer.SerializeToElement(new
        {
            name = "x",
            count = 3,
            ratio = 0.25,
            nested = new { token = "s3cr3t", list = new object[] { "s3cr3t", 1, true } },
        });
        var data = new ObjectData
        {
            Id = "1", TypeName = "T", DisplayName = "T", Kind = ObjectKind.Generic,
            Properties = new() { ["value"] = element },
            Children = [new ObjectData { Id = "2", TypeName = "T", DisplayName = "T", Kind = ObjectKind.Generic, Properties = new() { ["inner"] = element } }],
        };

        var plain = PlainJson.Normalize(data);

        var value = Assert.IsType<Dictionary<string, object?>>(plain.Properties["value"]);
        Assert.Equal("x", value["name"]);
        Assert.Equal(3L, value["count"]);
        var nested = Assert.IsType<Dictionary<string, object?>>(value["nested"]);
        Assert.Equal("s3cr3t", nested["token"]);
        Assert.Equal(["s3cr3t", 1L, true], Assert.IsType<List<object?>>(nested["list"]));
        Assert.IsType<Dictionary<string, object?>>(plain.Children![0].Properties["inner"]);
    }

    [Fact]
    public void PipeName_IsStablePerUserAndInstance_AndDistinctPerHost()
    {
        var a = RunspaceHostProtocol.PipeName("dev", "alice", "aaaaaaaaaaaa");
        Assert.Equal(a, RunspaceHostProtocol.PipeName("dev", "alice", "aaaaaaaaaaaa"));
        Assert.NotEqual(a, RunspaceHostProtocol.PipeName("e2e", "alice", "aaaaaaaaaaaa"));
        Assert.NotEqual(a, RunspaceHostProtocol.PipeName("dev", "bob", "aaaaaaaaaaaa"));
        Assert.NotEqual(a, RunspaceHostProtocol.PipeName("dev", "alice", "bbbbbbbbbbbb"));
        Assert.StartsWith("bpsh-v1-", a);
        // The user's name is a digest, never spelled into a name other users can list.
        Assert.DoesNotContain("alice", a);
    }

    [Fact]
    public void RedactHtml_ReplacesAValueAsWrittenAndAsHtmlEncoded()
    {
        var secret = "pa<ss&wo\"rd-0123456789";
        var set = RedactionSet.From([new SecretLease("S0", [], secret, SecretDelivery.Auto, DateTimeOffset.MaxValue)]);
        var html = "<td>" + System.Net.WebUtility.HtmlEncode("x a<b&\"c y") + "</td>";

        var redacted = SecretText.RedactHtml(set, html);

        Assert.DoesNotContain(System.Net.WebUtility.HtmlEncode(secret), redacted);
        Assert.StartsWith("<td>x ", redacted);
        Assert.EndsWith(" y</td>", redacted);
        // A value the encoding leaves alone is replaced as written.
        var plain = RedactionSet.From([new SecretLease("S1", [], "token-0123456789abcdef", SecretDelivery.Auto, DateTimeOffset.MaxValue)]);
        Assert.DoesNotContain("token-0123456789abcdef", SecretText.RedactHtml(plain, "<td>token-0123456789abcdef</td>"));
    }

    [Fact]
    public void ShellSnapshot_RoundTripsThroughTheEnvironmentEncoding()
    {
        var snapshot = new BeagleTerm.Utilities.UserShellEnvironment.Snapshot(
            new Dictionary<string, string> { ["PATH"] = "/a:/b", ["X"] = "é" }, "bash", TimeSpan.FromSeconds(1),
            new Dictionary<string, string> { ["ll"] = "ls -l" });

        var back = RunspaceHostMain.ReadShellSnapshot(RunspaceHostMain.WriteShellSnapshot(snapshot));

        Assert.NotNull(back);
        Assert.Equal("/a:/b", back!.Variables["PATH"]);
        Assert.Equal("é", back.Variables["X"]);
        Assert.Equal("bash", back.Shell);
        Assert.Equal("ls -l", back.Aliases!["ll"]);
        Assert.Null(RunspaceHostMain.ReadShellSnapshot("not base64!"));
        Assert.Null(RunspaceHostMain.ReadShellSnapshot(null));
    }

    [Fact]
    public void Classify_MapsEachFaultToTheKindTheDaemonTurnsBack()
    {
        Assert.Equal(RunspaceHostProtocol.Errors.Cancelled, RunspaceHostServer.Classify(new OperationCanceledException()).Kind);
        var cwd = RunspaceHostServer.Classify(new BeagleTerm.SessionServer.CwdSyncException("/nope", "missing"));
        Assert.Equal((RunspaceHostProtocol.Errors.CwdSync, "/nope", "missing"), (cwd.Kind, cwd.Path, cwd.Reason));
        Assert.Equal(RunspaceHostProtocol.Errors.Busy, RunspaceHostServer.Classify(new BeagleTerm.SessionServer.RunspaceBusyException()).Kind);
        Assert.Equal("user", RunspaceHostServer.Classify(new System.Management.Automation.RuntimeException("boom")).Kind);
        // Anything else is internal, and says nothing of what it was (security rule 3).
        var internalFault = RunspaceHostServer.Classify(new IOException("/home/secret/path"));
        Assert.Equal(RunspaceHostProtocol.Errors.Internal, internalFault.Kind);
        Assert.DoesNotContain("secret", internalFault.Message);
    }
}

/// <summary>The copy a host runs from: what goes into it, what names it, and when it may be removed.</summary>
public sealed class RunspaceHostCopyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bt-pshost-copy-" + Guid.NewGuid().ToString("N")[..8]);
    private string Source => Path.Combine(_root, "src");
    private string Install => Path.Combine(_root, "install");

    public RunspaceHostCopyTests()
    {
        Write("BeagleTerm.SessionServer.dll", "server");
        Write("BeagleTerm.Core.dll", "core-1");
        Write("System.Foo.dll", "foo");
        Write("Modules/PSReadLine/PSReadLine.psd1", "psd1");
        Write("session-server/linux-x64/BeagleTerm.SessionServer", "payload");
        Write("ptyhost/BeagleTerm.PtyHost.dll", "pty");
        Write("wwwroot/index.html", "<html/>");
        Write("BeagleTerm.SessionServer.pdb", "symbols");
    }

    private void Write(string rel, string content)
    {
        var path = Path.Combine(Source, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private RunspaceHostLauncher.Options Options => new(4, 512, 60, Source, Install, []);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void FilesToCopy_LeavesOutPayloadsThePtyHostTheWebRootAndSymbols()
    {
        var files = RunspaceHostLauncher.FilesToCopy(Source);
        Assert.Equal(["BeagleTerm.Core.dll", "BeagleTerm.SessionServer.dll", "Modules/PSReadLine/PSReadLine.psd1", "System.Foo.dll"], files);
    }

    [Fact]
    public void ContentHash_ChangesWithOurCode_AndNotWithAnUntouchedTree()
    {
        var first = RunspaceHostLauncher.ContentHash(Source, RunspaceHostLauncher.FilesToCopy(Source));
        Assert.Equal(first, RunspaceHostLauncher.ContentHash(Source, RunspaceHostLauncher.FilesToCopy(Source)));
        Write("BeagleTerm.Core.dll", "core-2"); // same length, different bytes: a rebuild of our own code
        Assert.NotEqual(first, RunspaceHostLauncher.ContentHash(Source, RunspaceHostLauncher.FilesToCopy(Source)));
    }

    [Fact]
    public void Install_CopiesOnce_ToADirectoryNamedByTheHash()
    {
        var dir = RunspaceHostLauncher.Install(Options);
        Assert.True(File.Exists(Path.Combine(dir, "BeagleTerm.SessionServer.dll")));
        Assert.True(File.Exists(Path.Combine(dir, "Modules", "PSReadLine", "PSReadLine.psd1")));
        Assert.False(Directory.Exists(Path.Combine(dir, "ptyhost")));
        Assert.False(File.Exists(Path.Combine(dir, "BeagleTerm.SessionServer.pdb")));
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(dir, "BeagleTerm.SessionServer.dll"));

        Assert.Equal(dir, RunspaceHostLauncher.Install(Options));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(dir, "BeagleTerm.SessionServer.dll")));
        Assert.Empty(Directory.GetDirectories(Install, ".staging-*"));
    }

    [Fact]
    public void Prune_RemovesCopiesNoLiveHostMarks_AndKeepsTheCurrentOne()
    {
        var old = RunspaceHostLauncher.Install(Options);
        Write("BeagleTerm.Core.dll", "core-2");
        var current = RunspaceHostLauncher.Install(Options);
        Write("BeagleTerm.Core.dll", "core-3");
        var marked = RunspaceHostLauncher.Install(Options);
        // A live process (this one) marks the third copy as in use.
        File.WriteAllText(Path.Combine(marked, $"{RunspaceHostLauncher.InUsePrefix}{Environment.ProcessId}"), "");

        RunspaceHostLauncher.PruneCopies(Options, keep: current);

        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(current));
        Assert.True(Directory.Exists(marked));
    }

    [Fact]
    public void Prune_TreatsAMarkerOfADeadProcessAsUnused()
    {
        var copy = RunspaceHostLauncher.Install(Options);
        File.WriteAllText(Path.Combine(copy, $"{RunspaceHostLauncher.InUsePrefix}{int.MaxValue - 7}"), "");
        RunspaceHostLauncher.PruneCopies(Options);
        Assert.False(Directory.Exists(copy));
    }
}
