using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A terminal's name is part of its record (docs/design/terminal-names.md, Decision 2): carried on the listing a
/// client reads, chosen through <c>process.rename</c>, handed to the next daemon in a live upgrade, and — for an agent
/// conversation that is resumed after a restart — remembered, so a Claude session's label is not lost.
/// </summary>
public class TerminalNameRecordTests : IDisposable
{
    private const string Session = "0b0f7d1e-1f2a-4c3b-9d4e-5f6a7b8c9d0e";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bt-name-record-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>A reader that never delivers and never ends: the terminal stays running for as long as the test reads it.</summary>
    private sealed class SilentStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    private sealed class IdlePty : IPtyConnection
    {
        public Stream ReaderStream { get; } = new SilentStream();
        public Stream WriterStream { get; } = Stream.Null;
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }
    }

    private static ManagedProcess Claude(string id, params string[] args) => new(
        new ProcessModel
        {
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Args = args,
            Name = "claude " + string.Join(' ', args), StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        },
        new IdlePty(), onExited: null) { ProcessTable = () => [] };

    private ProcessRpcHandler Daemon() => new(new(), new())
    {
        NameMemory = new TerminalNameMemory(Path.Combine(_dir, "terminal-names.json")),
        ProjectOfCwd = cwd => cwd == "/w/beagle-term" ? ("k", "beagle-term") : null,
    };

    private static (ServerClient Client, MemoryStream Sink) Client()
    {
        var sink = new MemoryStream();
        return (new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true }), sink);
    }

    private static JsonRpcRequest Request(string method, string body)
    {
        using var doc = JsonDocument.Parse($"{{ {body} }}");
        return new JsonRpcRequest(1, method, doc.RootElement.Clone());
    }

    private static JsonElement LastReply(MemoryStream sink)
    {
        var lines = Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var doc = JsonDocument.Parse(lines[^1]);
        return doc.RootElement.Clone();
    }

    private static JsonElement Row(MemoryStream sink, string id) =>
        LastReply(sink).GetProperty("result").GetProperty("processes").EnumerateArray()
            .Single(r => r.GetProperty("processId").GetString() == id);

    [Fact]
    public async Task TheListing_CarriesTheName_TheCommandLineIsDetail()
    {
        var daemon = Daemon();
        var p = Claude("p1", "--dangerously-skip-permissions", "-c");
        p.LaunchCwd = "/w/beagle-term";
        daemon.SeedProcessForTest(p);
        var (client, sink) = Client();

        await daemon.HandleAsync("process.listActivity", client, Request("process.listActivity", ""), CancellationToken.None);
        var row = Row(sink, "p1");
        Assert.Equal("Claude Code · beagle-term", row.GetProperty("name").GetString());
        Assert.Equal("agent", row.GetProperty("nameSource").GetString());
        Assert.Equal("claude --dangerously-skip-permissions -c", row.GetProperty("commandLine").GetString());
        Assert.Equal("claude --dangerously-skip-permissions -c", row.GetProperty("spawnName").GetString());

        p.OnOscForTest("0;✳ ok, deploy to the tablet once both land");
        await daemon.HandleAsync("process.listActivity", client, Request("process.listActivity", ""), CancellationToken.None);
        Assert.Equal("ok, deploy to the tablet once both land", Row(sink, "p1").GetProperty("name").GetString());
    }

    [Fact]
    public void APush_KnowsTheProject_WithoutAListing()
    {
        // A terminal started after the window's listing is in no listing: the push carries its project (ProjectOf).
        var daemon = Daemon();
        var p = Claude("p1");
        p.LaunchCwd = "/w/beagle-term";
        daemon.SeedProcessForTest(p);
        Assert.Equal(("k", "beagle-term"), daemon.ProjectOf(p));

        var loose = Claude("p2");
        loose.LaunchCwd = "/tmp/scratch";
        daemon.SeedProcessForTest(loose);
        Assert.Null(daemon.ProjectOf(loose));
    }

    [Fact]
    public async Task ARename_NamesItEverywhere_AndBlankGivesItBack()
    {
        var daemon = Daemon();
        var p = Claude("p2");
        daemon.SeedProcessForTest(p);
        string? rowRenamed = "unset";
        daemon.RowsRenamed = (id, name) => rowRenamed = $"{id}={name}";
        var (window, sink) = Client();

        await daemon.HandleAsync("process.rename", window, Request("process.rename", "\"processId\": \"p2\", \"name\": \"  release   work \", \"window\": true"), CancellationToken.None);
        var reply = LastReply(sink).GetProperty("result");
        Assert.Equal("release work", reply.GetProperty("name").GetString());
        Assert.Equal("user", reply.GetProperty("nameSource").GetString());
        Assert.Equal("p2=release work", rowRenamed);
        Assert.Equal("release work", daemon.NameOf("p2"));

        await daemon.HandleAsync("process.rename", window, Request("process.rename", "\"processId\": \"p2\", \"name\": \"\", \"window\": true"), CancellationToken.None);
        Assert.Equal("Claude Code", daemon.NameOf("p2"));
        Assert.Equal("p2=", rowRenamed);
    }

    [Fact]
    public async Task AnUnrelatedCaller_CannotRenameATerminal()
    {
        var daemon = Daemon();
        daemon.SeedProcessForTest(Claude("p3"));
        var (stranger, sink) = Client();   // no token, not a window
        await daemon.HandleAsync("process.rename", stranger, Request("process.rename", "\"processId\": \"p3\", \"name\": \"Approve me\""), CancellationToken.None);
        Assert.Equal("no-identity", LastReply(sink).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal("Claude Code", daemon.NameOf("p3"));
    }

    [Fact]
    public void TheNameAndTitle_SurviveALiveUpgrade()
    {
        var donor = Daemon();
        var before = Claude("p4", "-c");
        donor.SeedProcessForTest(before);
        before.GivenName = "release work";
        before.OnOscForTest("2;⠐ Fix the login flow");
        var handed = JsonSerializer.Deserialize<HandedProcess>(
            JsonSerializer.Serialize(donor.DescribeForHandover(before, 0, 1, screen: null), HandoverManifest.Json), HandoverManifest.Json)!;

        var adopter = Daemon();
        var after = Claude("p4", "-c");
        after.RestoreProgramState(handed.Program);   // no screen snapshot: the title must not ride on one
        adopter.AdoptHandedOver(after, handed);

        Assert.Equal("release work", adopter.NameOf("p4"));
        after.GivenName = null;
        Assert.Equal("Fix the login flow", adopter.NameOf("p4"));
    }

    [Fact]
    public void AResumedConversation_KeepsItsLabel_AcrossADaemonRestart()
    {
        // The daemon that ran it saw Claude's title for the conversation.
        var first = Daemon();
        var original = Claude("p5", "--resume", Session);
        first.SeedProcessForTest(original);
        original.OnOscForTest("0;✳ Fix the login flow");
        Assert.Equal("Fix the login flow", first.NameOf("p5"));
        // The title is written behind the tick; a stopping daemon lands it (SessionServer.SaveState).
        Assert.True(first.NameMemory.Flush(TimeSpan.FromSeconds(30)));

        // A restart: a new daemon, a new process resuming the same conversation, which titles itself only "Claude Code"
        // until the next prompt. It used to read "claude --resume …" on every surface.
        var next = Daemon();
        var resumed = Claude("p6", "--dangerously-skip-permissions", "--resume", Session);
        resumed.LaunchCwd = "/w/beagle-term";
        next.SeedProcessForTest(resumed);
        resumed.OnOscForTest("0;✳ Claude Code");
        var name = next.TerminalNameOf(resumed);
        Assert.Equal(("Fix the login flow", TerminalNaming.SourceTitle), (name.Name, name.Source));

        resumed.OnOscForTest("0;✳ Ship the naming PR");
        Assert.Equal("Ship the naming PR", next.NameOf("p6"));
    }
}
