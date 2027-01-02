using System.Security.Cryptography;
using System.Text;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Proof;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Proof;

/// <summary>The texts models write from proof: what they are given, what is checked, and what is said when one is not there.</summary>
public sealed class ProofDraftsTests : IDisposable
{
    private const string Id = "bl_0a1b2c";
    private readonly TestTempDir _temp = TestTempDir.Create("proof-drafts");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly ProofService _proof;
    private readonly ProofDrafts _drafts;
    private readonly List<string> _asked = [];
    /// <summary>What each model answers, in turn.</summary>
    private readonly Queue<string?> _writes = new(), _reviews = new();
    /// <summary>Set: models are at work until they are ended, and the first says so here.</summary>
    private TaskCompletionSource? _busy;

    public ProofDraftsTests()
    {
        File.WriteAllText(Path.Combine(_temp.Path, ProofSettings.FileName), "private \"Example Client\"\n");
        _proof = new ProofService(new ProofStore(Path.Combine(_temp.Path, "proof")), ProofSettings.In(_temp.Path, _ => { }), _time);
        _drafts = new ProofDrafts(Path.Combine(_temp.Path, "proof", "texts"), _proof.Store, _proof.Settings, cli => new Model(this, cli == "codex" ? _reviews : _writes), _time);
    }

    public void Dispose() => _temp.Dispose();

    private sealed class Model(ProofDraftsTests test, Queue<string?> answers) : IProofModel
    {
        public async Task<(string? Text, string? Problem)> AskAsync(string model, string instructions, string question, CancellationToken ct)
        {
            test._asked.Add(question);
            if (test._busy is { } busy) { busy.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); }
            var text = answers.Dequeue();
            return (text, text is null ? "no such CLI on this host" : null);
        }
    }

    private ProofRecord Hand(string kind, string name, string text, string id = Id, string project = "folder:/app")
    {
        var item = new BacklogItem { Id = id, Project = project, ProjectName = "app", Prompt = "do it", Title = "Faster search" };
        if (_proof.Store.Get(id) is null) _proof.Begin(item);
        var data = Encoding.UTF8.GetBytes(text);
        var key = _proof.BeginFile("c", item, id, kind, name, "search in use", "abcdef1234567", data.Length, Convert.ToHexStringLower(SHA256.HashData(data)));
        _proof.Part("c", key, 0, Convert.ToBase64String(data));
        _proof.Finished(id);
        return _proof.Store.Get(id)!;
    }

    private async Task<(ProofDraft Draft, string Text)> SettledAsync(string id)
    {
        await _drafts.SettledAsync().WaitAsync(TestTimeouts.Hang);
        var draft = _drafts.Get(id)!;
        return (draft, draft.WrittenAt is null ? "" : Encoding.UTF8.GetString(_drafts.Read(id)));
    }

    [Fact]
    public async Task What_the_review_found_is_mended_once_and_the_text_carries_its_evidence()
    {
        foreach (var text in new[] { "# Search\n\nIt is ten times as fast [F2].", "# Search\n\nIt is four times as fast [F2]." }) _writes.Enqueue(text);
        foreach (var said in new[] { "- F2 says four times, not ten.", "NONE" }) _reviews.Enqueue(said);
        _drafts.Follow(Hand(ProofKinds.PressRelease, "facts.md", "# Facts\n- The search took 4 s and takes 1 s now\n"));
        var (draft, written) = await SettledAsync(Id);
        Assert.Equal((DraftStage.Reviewed, "agy:gemini-4-neon-high", "codex:gpt-6.3-astra"), (draft.Stage, draft.Writer, draft.Reviewer));
        Assert.Empty(draft.Remarks);
        Assert.Contains("four times as fast [F2].", written);
        Assert.Contains("- [F2] The search took 4 s and takes 1 s now Source: Faster search (bl_0a1b2c, commit abcdef1234)", written);
        Assert.Contains("F2 says four times, not ten.", _asked[2]);
        // The same facts once more: nothing is asked again.
        _drafts.Follow(_proof.Store.Get(Id)!);
        Assert.Equal(DraftStage.Reviewed, _drafts.Get(Id)!.Stage);
    }

    [Fact]
    public async Task Without_a_reviewer_it_is_unreviewed_and_what_names_no_fact_is_said_all_the_same()
    {
        foreach (var _ in new[] { 1, 2 }) { _writes.Enqueue("# Search\n\nEverybody loves it.\n\nIt is fast [F9]."); _reviews.Enqueue(null); }
        _drafts.Follow(Hand(ProofKinds.PressRelease, "facts.md", "It is fast\n"));
        var (draft, _) = await SettledAsync(Id);
        Assert.Equal((DraftStage.Unreviewed, "no such CLI on this host", (string?)null), (draft.Stage, draft.Problem, draft.Reviewer));
        Assert.Equal(["[F9] names no fact.", "This part names no fact it rests on: \"Everybody loves it.\""], draft.Remarks);
    }

    [Fact]
    public async Task Without_a_writer_there_is_no_text_until_the_user_has_it_written_again()
    {
        _writes.Enqueue(null);
        _drafts.Follow(Hand(ProofKinds.PressRelease, "facts.md", "It is fast\n"));
        var (draft, _) = await SettledAsync(Id);
        Assert.Equal((DraftStage.Unwritten, "no such CLI on this host", (DateTime?)null), (draft.Stage, draft.Problem, draft.WrittenAt));
        _drafts.CatchUp();
        Assert.Equal(DraftStage.Unwritten, _drafts.Get(Id)!.Stage);
        _writes.Enqueue("# Fast\n\nIt is fast [F1].");
        _reviews.Enqueue("none");
        _drafts.Again(Id);
        Assert.Equal(DraftStage.Reviewed, (await SettledAsync(Id)).Draft.Stage);
    }

    [Fact]
    public async Task A_rewrite_that_brings_nothing_leaves_the_text_that_is_there()
    {
        _writes.Enqueue("# Fast\n\nIt is fast [F1].");
        _reviews.Enqueue("NONE");
        _drafts.Follow(Hand(ProofKinds.PressRelease, "facts.md", "It is fast\n"));
        var (before, text) = await SettledAsync(Id);
        _writes.Enqueue(null);
        _drafts.Again(Id);
        var (draft, still) = await SettledAsync(Id);
        Assert.Equal((DraftStage.Reviewed, text, before.Bytes, before.Writer, before.Reviewer, before.WrittenAt), (draft.Stage, still, draft.Bytes, draft.Writer, draft.Reviewer, draft.WrittenAt));
        Assert.Equal(("no such CLI on this host", (string?)null), (draft.RewriteProblem, draft.Problem));
        // From other facts the earlier text is none.
        _writes.Enqueue(null);
        _drafts.Follow(Hand(ProofKinds.PressRelease, "facts.md", "It is faster\n"));
        Assert.Equal((DraftStage.Unwritten, (string?)null), ((await SettledAsync(Id)).Draft.Stage, _drafts.Get(Id)!.RewriteProblem));
    }

    [Fact]
    public async Task No_model_reviews_what_it_wrote_itself()
    {
        Assert.Null(_proof.Settings.Write("reviewer", "agy:gemini-4-neon-high"));
        _writes.Enqueue("# Fast\n\nIt is fast [F1].");
        _drafts.Follow(Hand(ProofKinds.PressRelease, "facts.md", "It is fast\n"));
        var (draft, _) = await SettledAsync(Id);
        Assert.Equal((DraftStage.Unreviewed, (string?)null), (draft.Stage, draft.Reviewer));
        Assert.Contains("can't be the one that reviews it", draft.Problem);
        Assert.Single(_asked);
    }

    [Fact]
    public async Task A_server_that_stops_ends_its_models_and_leaves_the_text_asked_for()
    {
        _busy = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _drafts.Follow(Hand(ProofKinds.PressRelease, "facts.md", "It is fast\n"));
        await _busy.Task.WaitAsync(TestTimeouts.Hang);
        await _drafts.HoldAsync(TestTimeouts.Hang);
        await _drafts.SettledAsync().WaitAsync(TestTimeouts.Hang);
        _drafts.Again(Id);
        Assert.Equal((DraftStage.Writing, 1), (_drafts.Get(Id)!.Stage, _asked.Count));
        // The hand-over is called off.
        _busy = null;
        _writes.Enqueue("# Fast\n\nIt is fast [F1].");
        _reviews.Enqueue("NONE");
        _drafts.GoOn();
        Assert.Equal(DraftStage.Reviewed, (await SettledAsync(Id)).Draft.Stage);
    }

    [Fact]
    public async Task The_days_of_a_summary_are_those_of_the_users_clock()
    {
        // 9:00 UTC on the first is still the last of December there.
        Hand(ProofKinds.Report, "r.html", "<p>Saves time</p>");
        var midnight = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.FromHours(-10));
        Assert.Null(_drafts.Summarize("folder:/app", midnight.AddDays(1), midnight.AddDays(2)));
        _writes.Enqueue("# App\n\nIt helps [F1].");
        _reviews.Enqueue("NONE");
        await SettledAsync(_drafts.Summarize("folder:/app", midnight, midnight.AddDays(1))!.Id);
        Assert.Contains("2026-12-31 until before 2027-01-01", _asked[0]);
        Assert.DoesNotContain("2027-01-01", _asked[0][_asked[0].IndexOf("The facts:", StringComparison.Ordinal)..]);
    }

    [Fact]
    public async Task A_summary_is_of_the_projects_tasks_finished_in_that_time_and_no_model_hears_a_private_name()
    {
        Hand(ProofKinds.Report, "r.html", "<html><head><style>p{color:red}</style></head><body><p>Saves &amp; helps</p></body></html>");
        Hand(ProofKinds.Report, "r.html", "<p>of another project</p>", "bl_2", "folder:/other");
        _time.Advance(TimeSpan.FromDays(3));
        Hand(ProofKinds.Report, "r.html", "<p>too late</p>", "bl_3");
        var day = _time.GetUtcNow().UtcDateTime.Date;
        Assert.Null(_drafts.Summarize("folder:/app", day.AddDays(-30), day.AddDays(-20)));
        _writes.Enqueue("# App\n\nIt helps Example Client [F1].");
        _reviews.Enqueue("NONE");
        var asked = _drafts.Summarize("folder:/app", day.AddDays(-5), day.AddDays(-1))!;
        var (draft, text) = await SettledAsync(asked.Id);
        Assert.Equal((DraftStage.Reviewed, "summary", "app"), (draft.Stage, draft.Kind, draft.Title));
        Assert.Contains("It helps [private] [F1].", text);
        Assert.Contains("Saves & helps", _asked[0]);
        Assert.All(["color:red", "another project", "too late"], other => Assert.DoesNotContain(other, _asked[0]));
    }

    [Theory]
    [InlineData("agy:gemini-4-neon-high", true)]
    [InlineData("codex:gpt-6.3-astra", true)]
    [InlineData("claude:opus", false)]
    [InlineData("agy:claude-opus-5-6", false)]
    [InlineData("codex:--yolo", false)]
    [InlineData("codex:a b", false)]
    [InlineData("codex:", false)]
    public void A_writer_is_a_model_of_agy_or_codex_and_none_of_Claudes(string name, bool taken)
    {
        if (taken) Assert.Equal(name, ProofModelName.Parse(name).ToString());
        else Assert.Throws<FormatException>(() => ProofModelName.Parse(name));
    }

    [Fact]
    public void Codex_gets_no_tool_and_no_server_of_the_users_configuration()
    {
        Assert.Equal(["one", "slop-mcp"], CodexProofModel.ServersIn("""[{"name":"one","enabled":true},{"name":"slop-mcp","enabled":true}]"""));
        Assert.All(["""[{"name":"a.b"}]""", """[{"name":"a\n"}]""", "{}", "no json"], odd => Assert.Null(CodexProofModel.ServersIn(odd)));
        var line = string.Join(' ', CodexProofModel.Arguments("m", "/own", "/own/answer.txt", ["slop-mcp"]));
        Assert.All(["--sandbox read-only", "--web-search disabled", "--disable shell_tool", "--disable unified_exec", "--disable code_mode_host", "-c mcp_servers.slop-mcp.enabled=false"], part => Assert.Contains(part, line));
    }
}
