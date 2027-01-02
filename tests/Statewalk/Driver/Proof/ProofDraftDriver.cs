using System.Security.Cryptography;
using System.Text;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Proof;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/proof-draft.kdl: the real <see cref="ProofDrafts"/> over a real folder, with models that answer when the scenario says so.
///
/// Bindings: facts hands a file in through <see cref="ProofService"/> and tells <see cref="ProofDrafts.Follow"/>, as the daemon does; writeAgain is
/// <see cref="ProofDrafts.Again"/>; bothAnswer, noReviewer and noWriter let the models answer, or not, until nobody is at work; restart makes the
/// service anew from its files and has it catch up, while the one before it never gets an answer; handoverCalledOff is <see cref="ProofDrafts.HoldAsync"/>
/// and <see cref="ProofDrafts.GoOn"/>. Observed: the text's record, whether the text names
/// the newest facts, and whether a model is being asked. The writer's text is the facts it was given, so a text says which facts it is from.
/// </summary>
sealed class ProofDraftDriver : IScenarioDriver
{
    public const string Fixture = "a-press-release-from-facts";
    private const string Id = "bl_0123abcd";

    private sealed class Models
    {
        public readonly TaskCompletionSource<(bool Writes, bool Reads)> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Asked;
        public IProofModel Of(string cli) => new Model(this, cli == ProofModelName.Codex);

        private sealed class Model(Models all, bool reviews) : IProofModel
        {
            public async Task<(string? Text, string? Problem)> AskAsync(string model, string instructions, string question, CancellationToken ct)
            {
                Interlocked.Increment(ref all.Asked);
                var (writes, reads) = await all.Answer.Task.WaitAsync(ct);
                if (reviews) return reads ? ("NONE", null) : (null, "no codex CLI on this host");
                return writes ? ($"# News\n\n{question[question.IndexOf("facts number", StringComparison.Ordinal)..].Split('\n')[0]} [F1]", null) : (null, "no agy CLI on this host");
            }
        }
    }

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly string _directory;
    private readonly BacklogItem _item = new() { Id = Id, Project = "folder:/app", ProjectName = "app", Prompt = "do it", Title = "work" };
    private readonly ProofService _proof;
    private ProofDrafts _drafts = null!;
    private Models _models = new();
    private int _facts;

    public ProofDraftDriver(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
        _proof = new ProofService(new ProofStore(Path.Combine(directory, "proof")), ProofSettings.In(directory, _ => { }), _time);
        _proof.Begin(_item);
        _proof.Finished(Id);
        Start();
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private void Start()
    {
        _models = new();
        _drafts = new ProofDrafts(Path.Combine(_directory, "proof", "texts"), _proof.Store, _proof.Settings, cli => _models.Of(cli), _time);
        _drafts.CatchUp();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        switch (r.Action)
        {
            case "facts":
                var text = Encoding.UTF8.GetBytes($"facts number {++_facts}\n");
                var upload = _proof.BeginFile("c", _item, Id, ProofKinds.PressRelease, "facts.md", "the facts", null, text.Length, Convert.ToHexStringLower(SHA256.HashData(text)));
                _drafts.Follow(_proof.Part("c", upload, 0, Convert.ToBase64String(text)).Done!);
                return Reply.Done();
            case "writeAgain": return _drafts.Again(Id) is null ? Reply.Fault("there was nothing to write it from") : Reply.Done();
            case "bothAnswer": return await Answer(true, true);
            case "noReviewer": return await Answer(true, false);
            case "noWriter": return await Answer(false, false);
            case "restart": Start(); return Reply.Done();
            case "handoverCalledOff":
                await _drafts.HoldAsync(TimeSpan.FromSeconds(20));
                if (_drafts.Get(Id) is not { Stage: DraftStage.Writing }) return Reply.Fault("what was asked for was settled by a server that stopped");
                // Whoever is asked from here on is asked anew.
                Volatile.Write(ref _models.Asked, 0);
                _drafts.GoOn();
                return Reply.Done();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }

        async Task<Reply> Answer(bool writes, bool reads)
        {
            var models = _models;
            models.Answer.SetResult((writes, reads));
            await _drafts.SettledAsync().WaitAsync(TimeSpan.FromSeconds(20));
            // The next text is asked of models that have not answered yet.
            _models = new();
            return Reply.Done();
        }
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (_drafts.Get(Id) is not { } draft) return Reply.Ok("None");
        if (draft.Stage == DraftStage.Writing)
        {
            for (var i = 0; i < 1000 && Volatile.Read(ref _models.Asked) == 0; i++) await Task.Delay(5);
            return Reply.Ok(Volatile.Read(ref _models.Asked) > 0 ? $"{(draft.Kept is { } kept ? $"Again{kept}" : "Writing")}" : "Forgotten");
        }
        var ofTheseFacts = File.Exists(Path.Combine(_directory, "proof", "texts", Id + ".md"))
            && Encoding.UTF8.GetString(_drafts.Read(Id)).Contains($"facts number {_facts} [F1]", StringComparison.Ordinal);
        if (draft.Stage == DraftStage.Unwritten) return Reply.Ok(ofTheseFacts ? "Lost" : "Unwritten");
        return Reply.Ok(ofTheseFacts ? draft.Stage.ToString() : "Stale");
    }
}
