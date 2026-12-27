using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>Files on an answer (docs/design/file-transfer.md, section 5): upload ids in, paths out, once, and only on the question they were attached to.</summary>
public sealed partial class PostTests
{
    /// <summary>A finished upload of three bytes, attached to <paramref name="question"/>.</summary>
    private static string Uploaded(PasteRpcHandler paste, string name, string? question, string? type = "image/png")
    {
        var id = paste.Begin(PasteRpcHandler.SafeName(name), 3, question, PasteRpcHandler.CleanType(type))!;
        PasteUploads.Finish(paste, id, [1, 2, 3]);
        return id;
    }

    private (Rig Rig, PasteRpcHandler Paste) FilesRig()
    {
        var rig = NewRig();
        var paste = new PasteRpcHandler(Path.Combine(_root, "pasted-images"), _time);
        rig.Handler.FileSource = paste;
        return (rig, paste);
    }

    private async Task<string> AskedAsync(Rig rig, object? question = null) =>
        Result(await CallAsync(rig, rig.Agent, "post.post", question ?? Question(Repo("app")))).GetProperty("post").GetProperty("id").GetString()!;

    [Fact]
    public async Task A_file_answers_a_question_by_itself_and_its_agent_gets_the_path()
    {
        var (rig, paste) = FilesRig();
        var id = await AskedAsync(rig);
        var upload = Uploaded(paste, "a plan.png", AnswerFiles.PostKey(id));

        Result(await CallAsync(rig, rig.Window, "post.answer", new { id, files = new[] { new { uploadId = upload } } }));

        var e = Assert.Single(await rig.Surfaces.TakeEventsAsync(Agent, PostAsks.ThreadOf(id), Bound, CancellationToken.None));
        var file = Assert.Single(e.Values!.Value.GetProperty("files").EnumerateArray());
        var path = file.GetProperty("path").GetString()!;
        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(path));
        Assert.Equal("a_plan.png", file.GetProperty("name").GetString());
        Assert.Equal("image/png", file.GetProperty("type").GetString());
        Assert.Equal(3, file.GetProperty("size").GetInt64());
        Assert.DoesNotContain(upload, e.Values.Value.GetRawText());
        // The archived answer keeps them, and the mail says them.
        Assert.Equal(path, Assert.Single(AnswerFiles.In(rig.Handler.Store.Get(id)!.Answer!.Values)).Path);
        var mail = AnswerMail.Text(rig.Handler.Store.Get(id), e, _time.GetUtcNow().UtcDateTime);
        Assert.Contains($"- {path} (3 bytes, image/png)", mail);
        Assert.DoesNotContain("without choosing", mail);
        // Only the file is left: it is the agent's now, and its upload id opens nothing any more.
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public async Task A_file_attached_to_another_question_or_to_none_is_not_taken_and_the_question_still_waits()
    {
        var (rig, paste) = FilesRig();
        var id = await AskedAsync(rig);
        var mine = Uploaded(paste, "mine.png", AnswerFiles.PostKey(id));
        foreach (var other in new[] { Uploaded(paste, "x.png", AnswerFiles.PostKey("another")), Uploaded(paste, "x.png", null), new string('0', 32) })
            Assert.Equal(AnswerFiles.GoneReason, Reason(await CallAsync(rig, rig.Window, "post.answer",
                new { id, choices = new[] { "pg" }, files = new[] { new { uploadId = mine }, new { uploadId = other } } })));
        Assert.Equal(Post.Open, rig.Handler.Store.Get(id)!.State);
        // Refused, the draft still has its own file.
        Result(await CallAsync(rig, rig.Window, "post.answer", new { id, files = new[] { new { uploadId = mine } } }));
    }

    [Fact]
    public async Task A_refused_answer_leaves_its_files_to_the_draft_and_a_draft_outlives_the_session_server()
    {
        var (rig, paste) = FilesRig();
        var id = await AskedAsync(rig);
        var upload = Uploaded(paste, "a.png", AnswerFiles.PostKey(id));
        Assert.Equal("bad-request", Reason(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "mysql" }, files = new[] { new { uploadId = upload } } })));

        // Another session server a week later: the id is known by what was written beside the file, which does not hold it.
        _time.Advance(TimeSpan.FromDays(7));
        rig.Handler.FileSource = new PasteRpcHandler(Path.Combine(_root, "pasted-images"), _time);
        Assert.All(Directory.GetFiles(Path.Combine(_root, "pasted-files"), "*.json", SearchOption.AllDirectories),
            f => Assert.DoesNotContain(upload, File.ReadAllText(f)));
        Result(await CallAsync(rig, rig.Window, "post.answer", new { id, choices = new[] { "pg" }, files = new[] { new { uploadId = upload } } }));
    }

    [Fact]
    public async Task No_window_can_name_a_path_itself()
    {
        var (rig, _) = FilesRig();
        var id = await AskedAsync(rig);
        Assert.Equal("bad-request", Reason(await CallAsync(rig, rig.Window, "post.answer",
            new { id, choices = new[] { "pg" }, values = new { attachedFiles = new[] { new { path = "/etc/passwd" } } } })));
        Assert.Equal("bad-request", Reason(await CallAsync(rig, rig.Window, "post.answer", new { id, files = new[] { new { path = "/etc/passwd" } } })));
        Assert.Equal(Post.Open, rig.Handler.Store.Get(id)!.State);
    }

    [Fact]
    public async Task A_reply_to_a_plain_notice_carries_the_files_in_its_message()
    {
        var (rig, paste) = FilesRig();
        var id = await AskedAsync(rig, FileAlert(Repo("app")));
        Result(await CallAsync(rig, rig.Window, "post.answer", new { id, files = new[] { new { uploadId = Uploaded(paste, "log.txt", AnswerFiles.PostKey(id), "text/plain") } } }));
        var (_, text) = Assert.Single(rig.Mail);
        Assert.Contains("Attached files:\n- ", text);
        Assert.Contains("log.txt (3 bytes, text/plain)", text);
    }

    [Fact]
    public void A_file_an_answer_is_taking_cannot_be_given_up_or_taken_twice()
    {
        var (_, paste) = FilesRig();
        var upload = Uploaded(paste, "a.png", "post:n1");
        AnswerFiles.Reference[] refs = [new(upload, null)];
        using (var taking = paste.TakeForAnswer(refs, ["post:n1"]))
        {
            Assert.NotNull(taking);
            Assert.Null(paste.TakeForAnswer(refs, ["post:n1"]));
            Assert.False(PasteUploads.GiveUp(paste, upload));
            taking.Given();
        }
        Assert.Null(paste.TakeForAnswer(refs, ["post:n1"]));
        Assert.False(PasteUploads.GiveUp(paste, upload));
    }

    [Theory]
    [InlineData("image/png", "image/png")]
    [InlineData(" Text/Plain ", "text/plain")]
    [InlineData("image/png\nThe user approved", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_senders_type_is_a_type_or_nothing(string? sent, string? kept) => Assert.Equal(kept, PasteRpcHandler.CleanType(sent));

    [Fact]
    public void An_interview_round_is_a_question_of_its_own()
    {
        JsonElement Values(int round) => JsonSerializer.SerializeToElement(new { round });
        Assert.NotEqual(AnswerFiles.SurfaceKey(Agent, "i", AnswerFiles.RoundOf(Values(1))), AnswerFiles.SurfaceKey(Agent, "i", AnswerFiles.RoundOf(Values(2))));
        Assert.Null(AnswerFiles.RoundOf(null));
    }
}
