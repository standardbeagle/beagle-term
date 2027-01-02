using System.Security.Cryptography;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Proof;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Proof;

/// <summary>
/// What a finished task shows for itself: what is asked, what is taken, and how much is kept. Its way from stage to stage is the model's
/// (tests/Statewalk/models/proof-lifecycle.kdl).
/// </summary>
public sealed class ProofServiceTests : IDisposable
{
    private const string Id = "bl_0a1b2c", Other = "bl_ffff01";
    private static readonly byte[] Mp4 = [0, 0, 0, 24, .. "ftypisom"u8, 1, 2, 3, 4];

    private readonly TestTempDir _temp = TestTempDir.Create("proof");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly ProofService _proof;

    public ProofServiceTests() => _proof = Service();
    public void Dispose() => _temp.Dispose();

    private string Root => Path.Combine(_temp.Path, "proof");

    private ProofService Service(string? settings = null)
    {
        if (settings is not null) File.WriteAllText(Path.Combine(_temp.Path, ProofSettings.FileName), settings);
        return new ProofService(new ProofStore(Root), ProofSettings.In(_temp.Path, _ => { }), _time);
    }

    private static BacklogItem Item(string id = Id, string project = "folder:/app") =>
        new() { Id = id, Project = project, ProjectName = "app", Prompt = "do it", Title = "Faster search" };

    private ProofRecord Bring(ProofService proof, string kind, byte[] data, string name, string id = Id, string client = "c", int part = ProofService.MaxPartBytes)
    {
        _time.Advance(TimeSpan.FromSeconds(1));
        var key = proof.BeginFile(client, Item(id), id, kind, name, "search in use", "abcdef1", data.Length, Convert.ToHexStringLower(SHA256.HashData(data)));
        ProofRecord? done = null;
        for (var at = 0; at < data.Length; at += part)
            (_, done) = proof.Part(client, key, at, Convert.ToBase64String(data.AsSpan(at, Math.Min(part, data.Length - at))));
        return done!;
    }

    private static string Reason(Action act) => Assert.Throws<ProofService.Refusal>(act).Reason;
    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);
    private string[] Files(string id = Id) => [.. Directory.GetFiles(Path.Combine(Root, id)).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    [Fact]
    public void The_first_prompt_names_each_kind_that_is_wanted_and_how_to_hand_it_in()
    {
        var text = _proof.Begin(Item())!;
        foreach (var kind in ProofKinds.All) Assert.Contains($"bctl proof add {Id} {kind} FILE", text);
        Assert.Contains($"bctl proof skip {Id}", text);
        Assert.Contains("never a mock-up", text);
        Assert.Equal([(ProofKinds.Video, true), (ProofKinds.Presentation, false), (ProofKinds.Report, false), (ProofKinds.PressRelease, true)],
            _proof.Store.Get(Id)!.Asked.Select(a => (a.Kind, a.IfItApplies)));
    }

    [Fact]
    public void What_was_chosen_for_one_task_goes_before_its_project_and_that_before_the_computer()
    {
        var proof = Service("press-release \"never\"\nproject \"video=never,report=never folder:/app\"\n");
        proof.Begin(Item() with { Proof = "report=always" });
        Assert.Equal([ProofKinds.Presentation, ProofKinds.Report], proof.Store.Get(Id)!.Asked.Select(a => a.Kind));
        proof.Begin(Item("bl_0a1b2d") with { Proof = "hologram=always" });
        Assert.Equal([ProofKinds.Presentation], proof.Store.Get("bl_0a1b2d")!.Asked.Select(a => a.Kind));
    }

    [Fact]
    public void Where_nothing_is_wanted_nothing_is_asked_and_nothing_is_kept()
    {
        var proof = Service("video \"never\"\npresentation \"never\"\nreport \"never\"\npress-release \"never\"\n");
        Assert.Null(proof.Begin(Item()));
        Assert.Empty(proof.Store.List());
    }

    [Fact]
    public void A_reason_is_enough_for_what_was_wanted_only_if_it_applies()
    {
        _proof.Begin(Item());
        foreach (var kind in ProofKinds.All) _proof.Explain(Item(), Id, kind, "nothing to see");
        _proof.Finished(Id);
        var record = _proof.Store.Get(Id)!;
        Assert.Equal(ProofStage.Missing, record.Stage);
        Assert.Equal([ProofKinds.Presentation, ProofKinds.Report], record.Missing);
        Assert.Equal("nothing to see", record.Reasons.Single(r => r.Kind == ProofKinds.Report).Why);

        Bring(_proof, ProofKinds.Presentation, Text("<p>a</p>"), "slides.html");
        Assert.Equal(ProofStage.HandedIn, Bring(_proof, ProofKinds.Report, Text("<p>b</p>"), "report.HTM").Stage);
    }

    [Fact]
    public void A_file_comes_in_parts_and_is_read_back_as_it_was()
    {
        byte[] video = [.. Mp4, .. Enumerable.Range(0, 600_000).Select(i => (byte)(i * 7))];
        var piece = Bring(_proof, ProofKinds.Video, video, "demo.mp4").Piece(ProofKinds.Video)!;
        Assert.Equal((video.Length, "abcdef1", "search in use"), (piece.Bytes, piece.Commit, piece.Shows));
        using var read = new MemoryStream();
        while (read.Length < video.Length) read.Write(_proof.Read(Id, ProofKinds.Video, read.Length).Data);
        Assert.Equal(video, read.ToArray());
        Assert.Equal("bad-offset", Reason(() => _proof.Read(Id, ProofKinds.Video, video.Length + 1)));
        Assert.Equal("not-found", Reason(() => _proof.Read(Id, ProofKinds.Report, 0)));
    }

    [Fact]
    public void A_new_file_of_a_kind_replaces_the_one_before_it()
    {
        Bring(_proof, ProofKinds.Report, Text("one"), "r.html");
        var record = Bring(_proof, ProofKinds.Report, Text("two"), "r.html");
        Assert.Equal(["proof.json", Assert.Single(record.Pieces).File], Files());
        Assert.Equal("two", Encoding.UTF8.GetString(_proof.Read(Id, ProofKinds.Report, 0).Data));
    }

    [Fact]
    public void What_is_not_the_kind_it_is_said_to_be_is_not_taken_and_leaves_nothing()
    {
        Assert.Equal("bad-file", Reason(() => Bring(_proof, ProofKinds.Video, Text("not a video at all"), "a.mp4")));
        Assert.Equal("bad-file", Reason(() => Bring(_proof, ProofKinds.Video, Mp4, "a.webm")));
        Assert.Equal("bad-file", Reason(() => Bring(_proof, ProofKinds.Video, Mp4, "a.html")));
        Assert.Equal("bad-file", Reason(() => Bring(_proof, ProofKinds.Report, [0xff, 0xfe, 0x00], "a.html")));
        Assert.Equal("bad-request", Reason(() => Bring(_proof, "photo", Mp4, "a.png")));
        Assert.Empty(_proof.Store.Get(Id)!.Pieces);
        Assert.Empty(Directory.GetFiles(Path.Combine(Root, ".incoming")));
    }

    [Fact]
    public void An_upload_is_its_connections_in_order_and_what_it_said_it_is()
    {
        string Begin(string client, byte[] data, string? sha = null) =>
            _proof.BeginFile(client, Item(), Id, ProofKinds.Report, "r.html", "x", null, data.Length, sha ?? Convert.ToHexStringLower(SHA256.HashData(data)));
        var data = Text("hello");
        var key = Begin("a", data);
        var all = Convert.ToBase64String(data);
        Assert.Equal("no-upload", Reason(() => _proof.Part("b", key, 0, all)));
        Assert.Equal("bad-offset", Reason(() => _proof.Part("a", key, 2, all)));
        Assert.Equal("bad-part", Reason(() => _proof.Part("a", key, 0, Convert.ToBase64String(Text("hello and more")))));
        Begin("a", data);
        Assert.Equal("too-many", Reason(() => Begin("a", data)));
        _proof.ClientGone("a");
        Assert.Equal("no-upload", Reason(() => _proof.Part("a", key, 0, all)));

        var changed = Begin("a", data, Convert.ToHexStringLower(SHA256.HashData(Text("other"))));
        Assert.Equal("bad-file", Reason(() => _proof.Part("a", changed, 0, all)));
        var left = Begin("a", data);
        _time.Advance(ProofService.IdleLimit + TimeSpan.FromSeconds(1));
        Begin("b", data);
        Assert.Equal("no-upload", Reason(() => _proof.Part("a", left, 0, all)));
        Assert.Single(Directory.GetFiles(Path.Combine(Root, ".incoming")));
    }

    [Fact]
    public void One_task_keeps_no_more_than_its_limit()
    {
        var proof = Service("task-mb \"10\"");
        string Begin(string kind, string name, long bytes) => proof.BeginFile("c", Item(), Id, kind, name, "x", null, bytes, new string('a', 64));
        Assert.Equal("too-large", Reason(() => Begin(ProofKinds.Video, "a.mp4", 10 * 1024 * 1024 + 1)));
        Bring(proof, ProofKinds.Report, Text(new string('x', 1024 * 1024)), "r.html");
        Assert.Equal("too-large", Reason(() => Begin(ProofKinds.Video, "a.mp4", 9 * 1024 * 1024 + 1)));
        Begin(ProofKinds.Video, "a.mp4", 9 * 1024 * 1024);
        // In the place of the one that is there.
        Begin(ProofKinds.Report, "r.html", 10 * 1024 * 1024);
    }

    /// <summary>A record says how large its files are, so that the limit of a whole computer needs no such files here.</summary>
    private void Holds(string id, long bytes, ProofStage stage, string file)
    {
        var at = _time.GetUtcNow().UtcDateTime;
        _proof.Store.Save(new ProofRecord(id, "old", "folder:/app", "app", at) { Stage = stage, ChangedAt = at, Pieces = [new(ProofKinds.Video, file, bytes, "x", null, at), new(ProofKinds.Report, "report-1.html", 5, "x", null, at)] });
        foreach (var name in new[] { file, "report-1.html" }) File.WriteAllText(Path.Combine(Root, id, name), "x");
        _time.Advance(TimeSpan.FromMinutes(1));
    }

    [Theory]
    [InlineData("keep", false)]
    [InlineData("when-full", true)]
    public void A_full_computer_deletes_old_videos_only_if_the_user_said_so(string rule, bool makesRoom)
    {
        var proof = Service($"host-gb \"1\"\nold-videos \"{rule}\"");
        Holds("bl_01", 400L << 20, ProofStage.HandedIn, "video-1.mp4");
        Holds("bl_02", 400L << 20, ProofStage.Accepted, "video-2.mp4");
        Holds("bl_03", 224L << 20, ProofStage.Accepted, "video-3.mp4");
        string Begin(long bytes) => proof.BeginFile("c", Item(Other), Other, ProofKinds.Video, "a.mp4", "x", null, bytes, new string('a', 64));
        if (!makesRoom) Assert.Equal("full", Reason(() => Begin(100 << 20)));
        else
        {
            // One that is only begun costs no video.
            Begin(100 << 20);
            Assert.Contains("video-2.mp4", Files("bl_02"));
            proof.ClientGone("c");
            Bring(proof, ProofKinds.Video, Mp4, "a.mp4", Other);
        }
        // The oldest that the user has accepted, and no more than is needed. Never a report.
        Assert.Equal(makesRoom ? ["proof.json", "report-1.html"] : ["proof.json", "report-1.html", "video-2.mp4"], Files("bl_02"));
        Assert.Contains("video-1.mp4", Files("bl_01"));
        Assert.Contains("video-3.mp4", Files("bl_03"));
        if (makesRoom) Assert.Equal("gone", Reason(() => proof.Read("bl_02", ProofKinds.Video, 0)));
    }

    [Fact]
    public void No_video_goes_for_a_file_that_would_not_fit_all_the_same()
    {
        var proof = Service("host-gb \"1\"\nold-videos \"when-full\"");
        foreach (var id in new[] { "bl_01", "bl_02", "bl_03" }) Holds(id, 330L << 20, ProofStage.HandedIn, "video-1.mp4");
        Holds("bl_04", 10L << 20, ProofStage.Accepted, "video-4.mp4");
        Assert.Equal("full", Reason(() => proof.BeginFile("c", Item(Other), Other, ProofKinds.Video, "a.mp4", "x", null, 100 << 20, new string('a', 64))));
        Assert.Contains("video-4.mp4", Files("bl_04"));
    }

    [Fact]
    public void Videos_of_accepted_work_go_by_age_where_the_user_set_one()
    {
        var proof = Service("old-videos \"30\"");
        Holds("bl_01", 5, ProofStage.Accepted, "video-1.mp4");
        Holds("bl_02", 5, ProofStage.HandedIn, "video-2.mp4");
        _time.Advance(TimeSpan.FromDays(29));
        proof.Look([]);
        Assert.Contains("video-1.mp4", Files("bl_01"));
        _time.Advance(TimeSpan.FromDays(1));
        proof.Look([]);
        Assert.Equal(["proof.json", "report-1.html"], Files("bl_01"));
        Assert.NotNull(proof.Store.Get("bl_01")!.Piece(ProofKinds.Video)!.GoneAt);
        Assert.Contains("video-2.mp4", Files("bl_02"));
    }

    [Fact]
    public void An_end_that_a_restart_missed_is_taken_up_and_work_that_was_given_up_owes_nothing()
    {
        _proof.Begin(Item());
        _proof.Begin(Item(Other));
        var ended = Item() with { State = BacklogStates.Finished, ExitCode = 0 };
        _proof.Look([ended, ended with { Id = Other, Unsolved = true }]);
        Assert.Equal((ProofStage.Missing, ProofStage.Open), (_proof.Store.Get(Id)!.Stage, _proof.Store.Get(Other)!.Stage));
        // One that rests has to have said how it ended.
        var rests = Item() with { State = BacklogStates.Running };
        Assert.False(ProofService.IsFinished(rests));
        Assert.True(ProofService.IsFinished(rests with { LandingSaid = BacklogLanding.Landed }));
    }

    [Fact]
    public void Nothing_is_accepted_or_sent_back_while_its_agent_is_at_work()
    {
        _proof.Begin(Item());
        Assert.Equal("not-now", Reason(() => _proof.Accept(Id, Seen)));
        Assert.Equal("not-now", Reason(() => _proof.SendBack(Id, Seen, "no")));
        Assert.Equal("not-found", Reason(() => _proof.Accept("../x", default)));
        _proof.Finished(Id);
        Assert.Equal("bad-request", Reason(() => _proof.SendBack(Id, Seen, " ")));
        Assert.Equal(ProofStage.Accepted, _proof.Accept(Id, Seen).Stage);
        Assert.Equal("not-now", Reason(() => _proof.Accept(Id, Seen)));
    }

    private DateTime Seen => _proof.Store.Get(Id)!.ChangedAt;

    [Fact]
    public void A_word_on_something_that_changed_meanwhile_does_not_count()
    {
        _proof.Begin(Item());
        _proof.Finished(Id);
        var before = Seen;
        Bring(_proof, ProofKinds.Report, Text("another"), "r.html");
        Assert.Contains("changed since you looked", Assert.Throws<ProofService.Refusal>(() => _proof.Accept(Id, before)).Message);
        Assert.Equal("not-now", Reason(() => _proof.SendBack(Id, before, "no")));
        Assert.Equal(ProofStage.Accepted, _proof.Accept(Id, Seen).Stage);
    }

    [Fact]
    public void Another_agent_of_the_task_reads_why_it_was_sent_back_until_the_user_accepts()
    {
        Assert.DoesNotContain("sent back", _proof.Begin(Item()));
        _proof.Finished(Id);
        _proof.SendBack(Id, Seen, "Say who it is for");
        Assert.Contains("They said: Say who it is for", _proof.Begin(Item()));
        _proof.Finished(Id);
        _proof.Accept(Id, Seen);
        Assert.DoesNotContain("sent back", _proof.Begin(Item()));
    }

    [Fact]
    public void The_end_of_an_earlier_agent_does_not_finish_the_next_one()
    {
        var ended = Item() with { State = BacklogStates.Finished, ExitCode = 0, EndedAt = _time.GetUtcNow().UtcDateTime };
        _time.Advance(TimeSpan.FromMinutes(1));
        _proof.Begin(Item());
        _proof.Look([ended]);
        Assert.Equal(ProofStage.Open, _proof.Store.Get(Id)!.Stage);
    }

    [Fact]
    public void What_an_agent_is_typed_holds_the_longest_comment_whole()
    {
        var text = BacklogService.SentBackText(Item() with { Title = new string('t', BacklogNames.MaxTitleChars) }, new string('c', ProofService.MaxCommentChars - 1) + "!");
        Assert.InRange(text.Length, ProofService.MaxCommentChars, MessageRpcHandler.MaxTypedChars - 100); // and its signature
        Assert.EndsWith("c!", text);
    }

    [Fact]
    public void A_project_that_moves_takes_its_proof_along()
    {
        _proof.Begin(Item());
        _proof.MoveProject("folder:/app", "git:example.com/app", "App");
        Assert.Equal(("git:example.com/app", "App"), (_proof.Store.Get(Id)!.Project, _proof.Store.Get(Id)!.ProjectName));
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("bl_")]
    [InlineData("bl_../x")]
    public void What_is_no_id_of_an_item_names_no_folder(string id)
    {
        Assert.Equal("not-found", Reason(() => _proof.BeginFile("c", Item(), id, ProofKinds.Report, "r.html", "x", null, 1, new string('a', 64))));
        Assert.Throws<ArgumentException>(() => _proof.Store.Get(id));
        Assert.False(Directory.Exists(Root));
    }
}
