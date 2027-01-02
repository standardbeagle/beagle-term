using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Layout;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Store;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/desktop-layout-open.kdl against the daemon's own handlers, over a repository, a desktops.db and a trust file in a temp
/// directory.
///
/// Bindings:
///   trust, ignore                notice.action on the question, as last shown, from a window; from a connection that is none as the agent
///   edit, breaks                 the layout file is written again, with a comment that makes its bytes new, or with an error
///   restart                      every service is made again over the same files
///   open…                        desktop.openLayout {path, name}; a refusal must carry the reason its action names
///   openWithoutItsFolder         the same while the folder the file names is moved away
///   start                        desktop.startWaiting, from the same two
/// Observed: desktop.layouts (trust, and whether the layout is listed) and desktop.list (the desktops with its openedLayout, and
/// the terminal's waiting and args).
/// </summary>
sealed class DesktopLayoutOpenDriver : IScenarioDriver
{
    public const string Fixture = "a-repository-with-a-layout";

    private readonly string _dir, _repo;
    private readonly Peer _user = new(), _agent = new();
    private SessionStore _store = null!;
    private DesktopRpcHandler _desktops = null!;
    private PostRpcHandler _notices = null!;
    private ProjectConfigService _config = null!;
    private string? _first, _copy, _process;
    private bool _failed;
    private int _writes;

    public DesktopLayoutOpenDriver(string dir)
    {
        _dir = dir;
        _repo = Path.Combine(dir, "repo");
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
        Directory.CreateDirectory(Path.Combine(_repo, ".beagleterm"));
        Directory.CreateDirectory(Path.Combine(_repo, "web"));
        File.WriteAllText(Path.Combine(_repo, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(_repo, ".git", "config"), "[remote \"origin\"]\n\turl = https://example.com/acme/shop\n");
        _user.Client.TryDeclareWindow();
        WriteLayout("terminal \"server\" folder=\"web\" { command \"npm\" \"run\" \"dev\" }");
        StartDaemon();
    }

    private void StartDaemon()
    {
        _store = new SessionStore(Path.Combine(_dir, "desktops.db"));
        var projects = new ProjectRpcHandler(new ProjectRegistry(null, TimeProvider.System, home: Path.Combine(_dir, "home")))
        {
            ResolveRepo = p => RepoIdentityResolver.Resolve(p),
        };
        _notices = new PostRpcHandler(new PostStore(Path.Combine(_dir, "posts.db")), projects);
        _config = new ProjectConfigService(new ProjectTrustStore(Path.Combine(_dir, "project-trust.json")), _notices.Store, projects.Registry)
        {
            ResolveRepo = projects.ResolveRepo,
        };
        projects.Config = _config;
        _notices.Carries = _config.Answer;
        _desktops = new DesktopRpcHandler(new LayoutService(_store, keepsAWindowTab: false)) { ProjectConfig = _config };
    }

    private void WriteLayout(string entry)
    {
        File.WriteAllText(Path.Combine(_repo, ".beagleterm", "dev.layout.kdl"), $"// {++_writes}\nlayout \"dev\" {{\n    {entry}\n}}\n");
        _config?.Written(RepoPaths.RealPath(_repo));
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "trust": return await AnswerAsync(r, "trust");
            case "ignore": return await AnswerAsync(r, "ignore");
            case "edit":
                WriteLayout("terminal \"server\" folder=\"web\" { command \"npm\" \"run\" \"dev\" }");
                return Reply.Done();
            case "breaks":
                WriteLayout("terminal \"server\" folder=\"../elsewhere\" { command \"npm\" }");
                return Reply.Done();
            case "restart":
                _store.Dispose();
                StartDaemon();
                return Reply.Done();
            case "openTrusted":
            {
                var opened = await OpenAsync();
                if (Rpc.Refusal(opened) is { } refused) return Reply.Fault($"refused: {refused.Code} {refused.Message}");
                _first = opened.GetProperty("result").GetProperty("id").GetString();
                return opened.GetProperty("result").GetProperty("opened").GetBoolean() ? Reply.Done() : Reply.Fault("it says the desktop was there");
            }
            case "openAgain":
            {
                var again = await OpenAsync();
                if (Rpc.Refusal(again) is { } refused) return Reply.Fault($"refused: {refused.Code} {refused.Message}");
                return again.GetProperty("result").GetProperty("opened").GetBoolean() ? Reply.Fault("it made another desktop") : Reply.Done();
            }
            case "openAnother":
            {
                var copy = await OpenAsync(another: true);
                if (Rpc.Refusal(copy) is { } refused) return Reply.Fault($"refused: {refused.Code} {refused.Message}");
                _copy = copy.GetProperty("result").GetProperty("id").GetString();
                return Reply.Done();
            }
            case "openUntrusted": return await FailsAsync("untrusted");
            case "openDeclined": return await FailsAsync("declined");
            case "openBroken": return await FailsAsync("broken");
            case "openWithoutItsFolder":
                Directory.Move(Path.Combine(_repo, "web"), Path.Combine(_repo, "web-away"));
                try { return await FailsAsync("broken"); }
                finally { Directory.Move(Path.Combine(_repo, "web-away"), Path.Combine(_repo, "web")); }
            case "start":
                return Rpc.Refusal(await Rpc.CallAsync(_desktops, Who(r), "desktop.startWaiting", new JsonObject { ["processId"] = _process ?? "none", ["waiting"] = new JsonArray("npm", "run", "dev") })) ?? Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> AnswerAsync(Request r, string button)
    {
        await LayoutsAsync(); // whoever looks raises the question
        if (_notices.Store.List().SingleOrDefault(n => n.Category == ProjectConfigService.NoticeCategory) is not { } question) return Reply.Fault("nothing was asked");
        return Rpc.Refusal(await Rpc.CallAsync(_notices, Who(r), "notice.action", new JsonObject { ["id"] = question.Id, ["actionId"] = button, ["seen"] = question.UpdatedAt.ToString("O") })) ?? Reply.Done();
    }

    private Task<JsonElement> LayoutsAsync() => Rpc.CallAsync(_desktops, _user, "desktop.layouts", new JsonObject { ["path"] = _repo });

    private Task<JsonElement> OpenAsync(bool another = false) =>
        Rpc.CallAsync(_desktops, _user, "desktop.openLayout", new JsonObject { ["path"] = _repo, ["name"] = "dev", ["another"] = another });

    private async Task<Reply> FailsAsync(string reason)
    {
        var refused = Rpc.Refusal(await OpenAsync());
        _failed = true;
        return refused?.Code == reason ? Reply.Done() : Reply.Fault($"expected {reason}, got {refused?.Code ?? "a desktop"}");
    }

    private Peer Who(Request r) => r.Role == "user" ? _user : _agent;

    private static bool Has(JsonElement e, string field, JsonValueKind kind) => e.TryGetProperty(field, out var v) && v.ValueKind == kind;

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Layout")
        {
            var answer = (await LayoutsAsync()).GetProperty("result");
            if (answer.GetProperty("layouts").GetArrayLength() == 0) return Reply.Ok(answer.GetProperty("errors").GetArrayLength() > 0 ? "Broken" : "Other(no layout)");
            return Reply.Ok(answer.GetProperty("trust").GetString() switch
            {
                "untrusted" => "Asked", "trusted" => "Trusted", "declined" => "Declined", var other => $"Other({other})",
            });
        }

        var frame = await Rpc.CallAsync(_desktops, _user, "desktop.list", new JsonObject());
        var rows = frame.GetProperty("result").GetProperty("desktops").EnumerateArray()
            .Where(d => Has(d, "openedLayout", JsonValueKind.Object)).ToList();
        if (machine == "Copy")
            return Reply.Ok(_copy is null ? "None" : rows.Any(d => d.GetProperty("id").GetString() == _copy) ? "Made" : "Other(gone)");

        var own = rows.Where(d => d.GetProperty("id").GetString() != _copy).ToList();
        if (machine == "Desktop")
        {
            if (own.Count > 1) return Reply.Ok("Doubled");
            if (own.Count == 0) return Reply.Ok(_failed ? "Failed" : "Absent");
            return Reply.Ok(own[0].GetProperty("id").GetString() != _first ? "OpenUntrusted"
                : own[0].GetProperty("processes").GetArrayLength() == 2 ? "Open" : "Other(half)");
        }
        if (own.Count == 0) return Reply.Ok("NotThere");
        var terminal = own[0].GetProperty("processes").EnumerateArray().Single(p => p.GetProperty("type").GetString() == "pty");
        _process = terminal.GetProperty("id").GetString();
        var waits = Has(terminal, "waiting", JsonValueKind.Array);
        var runs = Has(terminal, "args", JsonValueKind.Array);
        return Reply.Ok((waits, runs) switch
        {
            (true, false) => "Waiting", (false, true) => "Started", _ => $"Other(waiting {waits}, args {runs})",
        });
    }
}
