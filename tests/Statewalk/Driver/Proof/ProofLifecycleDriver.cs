using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Proof;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/proof-lifecycle.kdl: a <see cref="ProofRpcHandler"/> over a real folder, made anew from its files before every step, as a server that
/// has just started is.
///
/// Bindings: bring and explain are proof.begin with proof.part, and proof.skip, from the connection of the item's terminal with its token; accept
/// and sendBack are proof.accept and proof.sendBack from a window, with the time of what it listed; answerUnseen is both with an earlier time; finish and finishToldAgain are
/// <see cref="ProofService.Finished"/>, which the daemon calls where the backlog says that an agent is finished; startAnew is
/// <see cref="ProofService.Begin"/>, which writes the first prompt. Observed: proof.list, and whether the report in it came after the last start,
/// the last time it was sent back and the yes. A minute passes before every step.
/// </summary>
sealed class ProofLifecycleDriver : IScenarioDriver
{
    public const string Fixture = "a-task-that-brings-a-report";
    private const string Id = "bl_0123abcd", Terminal = "sw-proof";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly string _directory;
    private readonly BacklogItem _item = new() { Id = Id, Project = "folder:/app", ProjectName = "app", Prompt = "do it", Title = "work", ProcessId = Terminal };
    private readonly Peer _agent = new(), _user = new();
    private readonly string _token = ProcessTokens.Issue(Terminal);
    private DateTimeOffset _brought, _began, _sentBack, _accepted;
    private int _reports;

    public ProofLifecycleDriver(string directory)
    {
        _user.Client.TryDeclareWindow();
        _directory = directory;
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, ProofSettings.FileName), "video \"never\"\npresentation \"never\"\npress-release \"never\"\n");
        Begin();
    }

    public void Dispose()
    {
        ProcessTokens.Revoke(Terminal);
        Directory.Delete(_directory, recursive: true);
    }

    private ProofRpcHandler Started() =>
        new(new ProofService(new ProofStore(Path.Combine(_directory, "proof")), ProofSettings.In(_directory, _ => { }), _time), id => id == Id ? _item : null, () => []);

    private void Begin()
    {
        if (Started().Service.Begin(_item) is null) throw new InvalidOperationException("the agent was not asked for anything");
        _began = _time.GetUtcNow();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        var now = _time.GetUtcNow();
        var handler = Started();
        switch (r.Action)
        {
            case "startAnew": Begin(); return Reply.Done();
            case "finish" or "finishToldAgain": handler.Service.Finished(Id); return Reply.Done();
            case "explain": return await Agent("proof.skip", new() { ["id"] = Id, ["kind"] = ProofKinds.Report, ["why"] = "nothing to say" }) ?? Reply.Done();
            case "accept":
                _accepted = now;
                return await Ask(_user, "proof.accept", new() { ["id"] = Id, ["seen"] = Seen() }) ?? Reply.Done();
            case "answerUnseen":
                foreach (var word in new[] { "proof.accept", "proof.sendBack" })
                    if (await Ask(_user, word, new() { ["id"] = Id, ["seen"] = "2026-01-01T00:00:00Z", ["comment"] = "no" }) is null) return Reply.Fault($"{word} was taken for something the user had not seen");
                return Reply.Done();
            case "sendBack":
                _sentBack = now;
                return await Ask(_user, "proof.sendBack", new() { ["id"] = Id, ["seen"] = Seen(), ["comment"] = "Say who it is for" }) ?? Reply.Done();
            case "bring":
                _brought = now;
                var page = Encoding.UTF8.GetBytes($"<p>report {++_reports}</p>");
                JsonElement begun = default;
                return await Agent("proof.begin", new()
                {
                    ["id"] = Id, ["kind"] = ProofKinds.Report, ["name"] = "report.html", ["shows"] = "what is better", ["bytes"] = page.Length,
                    ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(page)),
                }, answer => begun = answer)
                    ?? await Agent("proof.part", new() { ["upload"] = begun.GetProperty("upload").GetString(), ["offset"] = 0, ["data"] = Convert.ToBase64String(page) })
                    ?? Reply.Done();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }

        string Seen() => JsonSerializer.SerializeToElement(handler.Service.Store.Get(Id)!.ChangedAt).GetString()!;

        Task<Reply?> Agent(string method, JsonObject args, Action<JsonElement>? take = null)
        {
            args[ProcessTokens.Param] = _token;
            return Ask(_agent, method, args, take);
        }

        async Task<Reply?> Ask(Peer peer, string method, JsonObject args, Action<JsonElement>? take = null)
        {
            var frame = await Rpc.CallAsync(handler, peer, method, args);
            if (Rpc.Refusal(frame) is { } refused) return refused;
            take?.Invoke(frame.GetProperty("result"));
            return null;
        }
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var proof = (await Rpc.CallAsync(Started(), _user, "proof.list", new() { ["id"] = Id })).GetProperty("result").GetProperty("proofs")[0];
        var there = proof.GetProperty("missing").GetArrayLength() == 0;
        return Reply.Ok(proof.GetProperty("stage").GetString() switch
        {
            "open" => there ? "Brought" : "Empty",
            "missing" => "Missing",
            "handedIn" => _brought < _began ? "EarlierShown" : _brought < _sentBack ? "ShownAgain" : "HandedIn",
            "accepted" => _brought > _accepted ? "AcceptedUnseen" : "Accepted",
            "sentBack" => "SentBack",
            var other => other ?? "none",
        });
    }
}
