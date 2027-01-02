using System.Text;
using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>
/// A desktop layout as a file (docs/features/desktop-layouts.md): what the reader takes and refuses, and that the writer's text
/// reads back the same.
/// </summary>
public sealed class DesktopLayoutFileTests
{
    private const string Dev = """
        version 1
        layout "dev" {
            desktop "Web shop"
            column "main" type="preview"
            column "side" type="compact"
            console "shell" folder="web"
            terminal "server" folder="web" front=true {
                command "npm" "run" "dev" wait=false
            }
            terminal "logs" host="workspace://dev@buildbox" {
                command "tail" "-f" "my file"
                place "drawer" column="side" size=30 pinned=true
            }
            browser "docs" url="http://localhost:3000/a?b=c"
            file "readme" path="./docs//README.md"
            panes {
                split "h" {
                    pane "server" size=0.6
                    split "v" size=0.4 pinned=true { pane "docs"; pane "readme" }
                }
            }
        }
        """;

    private static ParsedConfig Parse(string text) => ProjectConfigParser.Parse([new ProjectConfigFile("dev.layout.kdl", text, text.Length)]);

    private static DesktopLayoutFile One(string text)
    {
        var p = Parse(text);
        Assert.Empty(p.Errors);
        return Assert.Single(p.Layouts);
    }

    [Fact]
    public void A_layout_says_what_each_entry_shows_and_where()
    {
        var l = One(Dev);
        Assert.Equal(("dev", "Web shop"), (l.Name, l.Title));
        Assert.Equal(["shell", "server", "logs", "docs", "readme"], l.Tiles.Select(t => t.Name));
        var server = l.Tiles[1];
        Assert.Equal(("web", false, true), (server.Folder, server.Waits, server.Front));
        Assert.Equal("npm run dev", server.CommandLine);
        var logs = l.Tiles[2];
        Assert.True(logs.Waits);
        Assert.Equal("tail -f 'my file'", logs.CommandLine);
        Assert.Equal(new ProcessPlacement(ProcessPlacement.Drawer, 30, true, "side"), logs.Place);
        Assert.Equal("docs/README.md", l.Tiles[4].Shows);
        Assert.Equal(["server", "docs", "readme"], l.Panes!.Tiles);
    }

    [Fact]
    public void What_is_written_reads_back_the_same()
    {
        var l = One(Dev);
        var text = DesktopLayoutWriter.Write(l);
        Assert.Equal(text, DesktopLayoutWriter.Write(One(text)));
        Assert.Equal(l.Tiles.Select(t => (t.Kind, t.Name, t.Folder, t.Host, t.CommandLine, t.Waits, t.Shows, t.Place, t.Front)),
            One(text).Tiles.Select(t => (t.Kind, t.Name, t.Folder, t.Host, t.CommandLine, t.Waits, t.Shows, t.Place, t.Front)));

        string[] odd = ["sh", "-c", "", "say \"hi\" \\ there // no comment", "a{b};c=d", "#true"];
        var back = One(DesktopLayoutWriter.Write(l with { Panes = null, Tiles = [l.Tiles[1] with { Argv = odd }] }));
        Assert.Equal(odd, back.Tiles[0].Argv);
    }

    [Theory]
    [InlineData("terminal \"a\" folder=\"../x\" { command \"ls\" }", "inside the repository")]
    [InlineData("terminal \"a\" folder=\"/etc\" { command \"ls\" }", "inside the repository")]
    [InlineData("terminal \"a\" folder=\"C:/x\" { command \"ls\" }", "inside the repository")]
    [InlineData("file \"a\" path=\"a/../../x\"", "inside the repository")]
    [InlineData("terminal \"a\"", "has no command")]
    [InlineData("terminal \"a\" { command \"\" \"x\" }", "takes the program")]
    [InlineData("terminal \"a\" { command \"ls\\nrm\" }", "on one line")]
    [InlineData("terminal \"a\" { command \"ls\" \"\u202Egnp\" }", "on one line")]
    [InlineData("terminal \"a\" { command \"ls\" wait=\"no\" }", "wait=")]
    [InlineData("terminal \"a\" { env \"X\" \"1\" }", "unknown entry \"env\"")]
    [InlineData("terminal \"a\" env=\"X\" { command \"ls\" }", "unknown property")]
    [InlineData("terminal \"a\" host=\"ssh://dev:secret@box\" { command \"ls\" }", "without a password")]
    [InlineData("terminal \"a\" host=\"ssh://-oProxyCommand=x\" { command \"ls\" }", "takes an address")]
    [InlineData("terminal \"a\" host=\"wsl://Ubuntu\" folder=\"web\" { command \"ls\" }", "give one of them")]
    [InlineData("browser \"a\" url=\"file:///etc/passwd\"", "http or https")]
    [InlineData("browser \"a\" url=\"http://u:p@x/\"", "without a user")]
    [InlineData("console \"a\"; console \"b\"", "one console")]
    [InlineData("console \"a\"; browser \"a\" url=\"http://x/\"", "two entries are called")]
    [InlineData("console \"a\"; panes { pane \"b\" }", "no entry of that name")]
    [InlineData("console \"a\"; panes { split \"h\" { pane \"a\"; pane \"a\" } }", "two panes")]
    [InlineData("console \"a\" { place \"drawer\" column=\"none\" }", "no column")]
    [InlineData("floating \"a\"", "unknown entry \"floating\"")]
    [InlineData("desktop \"only a name\"", "has 0 entries")]
    public void A_wrong_layout_says_what_and_where_and_gives_nothing(string entry, string expected)
    {
        var p = Parse($"version 1\nlayout \"dev\" {{\n{entry}\n}}\n");
        Assert.Empty(p.Layouts);
        Assert.Contains(p.Errors, e => e.ToString().StartsWith("dev.layout.kdl:", StringComparison.Ordinal) && e.Message.Contains(expected));
    }

    [Fact]
    public void A_command_too_long_to_be_read_in_the_question_is_refused()
    {
        var p = Parse($"layout \"dev\" {{ terminal \"a\" {{ command \"echo\" \"{new string('x', DesktopLayoutParser.MaxCommandChars)}\" }} }}");
        Assert.Empty(p.Layouts);
        Assert.Contains("Put it in a script", Assert.Single(p.Errors).Message);
    }

    [Fact]
    public void More_entries_than_the_question_can_list_give_no_layout_at_all()
    {
        var layouts = Enumerable.Range(0, 4).Select(i => $"layout \"l{i}\" {{\n" + string.Concat(Enumerable.Range(0, 32)
            .Select(t => $"browser \"b{t}\" url=\"http://x/\"\n")) + "}\n");
        var p = Parse(string.Concat(layouts));
        Assert.Empty(p.Layouts);
        Assert.Contains("128 entries in all", Assert.Single(p.Errors).Message);
    }

    [Theory]
    [InlineData(true, "curl", "-H", "Authorization: Bearer abcdefghijkl")]
    [InlineData(true, "deploy", "--token", "abc123")]
    [InlineData(true, "deploy", "--api-key=abc123")]
    [InlineData(true, "env", "DB_PASSWORD=hunter2", "npm", "start")]
    [InlineData(true, "psql", "postgres://shop:hunter2@db/shop")]
    [InlineData(true, "gh-thing", "ghp_abcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData(true, "x", "aB3dE5fG7hI9jK1lM3nO5pQ7rS9tU1vW")]
    [InlineData(false, "npm", "run", "dev")]
    [InlineData(false, "deploy", "--token", "$DEPLOY_TOKEN")]
    [InlineData(false, "git", "show", "0123456789abcdef0123456789abcdef01234567")]
    [InlineData(false, "dotnet", "watch", "--project", "src/Shop.Web.Application.Frontend/Shop.csproj")]
    public void A_command_that_looks_like_it_holds_a_secret_is_known(bool secret, params string[] argv) =>
        Assert.Equal(secret, DesktopLayoutSaver.LooksSecret(argv));
}

/// <summary>Saving and opening through the daemon's own handlers: trust, what is left out, all or nothing, and not twice.</summary>
public sealed class DesktopLayoutRpcTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("layouts");
    private readonly SessionStore _store = TempStore.Create();
    private readonly LayoutService _layout;
    private readonly DesktopRpcHandler _desktops;
    private readonly PostRpcHandler _notices;
    private readonly ProjectConfigService _config;
    private readonly (ServerClient Client, MemoryStream Sink) _window = NewPeer(), _agent = NewPeer();

    public DesktopLayoutRpcTests()
    {
        var projects = new ProjectRpcHandler(new ProjectRegistry(null, TimeProvider.System, home: Path.Combine(_temp.Path, "home")))
        {
            ResolveRepo = p => RepoIdentityResolver.Resolve(p),
        };
        _notices = new PostRpcHandler(new PostStore(null, TimeProvider.System), projects);
        _config = new ProjectConfigService(new ProjectTrustStore(null), _notices.Store, projects.Registry) { ResolveRepo = projects.ResolveRepo };
        projects.Config = _config;
        _notices.Carries = _config.Answer;
        _layout = new LayoutService(_store, keepsAWindowTab: false);
        _desktops = new DesktopRpcHandler(_layout) { ProjectConfig = _config };
        Assert.True(_window.Client.TryDeclareWindow());
    }

    public void Dispose()
    {
        _store.Dispose();
        _temp.Dispose();
    }

    private static (ServerClient, MemoryStream) NewPeer()
    {
        var sink = new MemoryStream();
        return (new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true }), sink);
    }

    private string Repo(string name)
    {
        var repo = Path.Combine(_temp.Path, name);
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        File.WriteAllText(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(repo, ".git", "config"), $"[remote \"origin\"]\n\turl = https://example.com/acme/{name}\n");
        Directory.CreateDirectory(Path.Combine(repo, "web"));
        File.WriteAllText(Path.Combine(repo, "README.md"), "# shop\n");
        return RepoPaths.RealPath(repo);
    }

    private static string FileOf(string repo, string layout) => Path.Combine(repo, ".beagleterm", layout + ".layout.kdl");

    private void WriteLayout(string repo, string text)
    {
        Directory.CreateDirectory(Path.Combine(repo, ".beagleterm"));
        File.WriteAllText(FileOf(repo, "dev"), text);
        _config.Written(repo);
    }

    private static async Task<JsonElement> CallAsync(RpcHandlerBase handler, (ServerClient Client, MemoryStream Sink) peer, string method, object args)
    {
        peer.Sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!;
        await handler.HandleAsync(method, peer.Client, request, CancellationToken.None);
        var text = Encoding.UTF8.GetString(peer.Sink.ToArray());
        return JsonDocument.Parse(text.Split('\n', StringSplitOptions.RemoveEmptyEntries).First(l => l.Contains("\"id\":7"))).RootElement.Clone();
    }

    private async Task<JsonElement> OkAsync(string method, object args)
    {
        var reply = await CallAsync(_desktops, _window, method, args);
        return reply.TryGetProperty("result", out var r) ? r : throw new Xunit.Sdk.XunitException("error reply: " + reply);
    }

    private async Task<string> RefusedAsync(string method, object args) =>
        (await CallAsync(_desktops, _window, method, args)).GetProperty("error").GetProperty("data").GetProperty("reason").GetString()!;

    private Post Question(string repo) => Assert.Single(_notices.Store.List(), n => n.Category == ProjectConfigService.NoticeCategory && n.Body!.Contains($"`{repo}`"));

    private async Task AnswerAsync(string repo, string button)
    {
        await OkAsync("desktop.layouts", new { path = repo });
        var q = Question(repo);
        var reply = await CallAsync(_notices, _window, "notice.action", new { id = q.Id, actionId = button, seen = q.UpdatedAt.ToString("O") });
        Assert.True(reply.TryGetProperty("result", out _), reply.ToString());
    }

    private void Add(string desktop, string id, string type, string? command = null, string[]? args = null, string? cwd = null, string? uri = null, string? name = null) =>
        _layout.AddProcess(desktop, new DesktopProcess
        {
            Id = id, DesktopId = desktop, Name = name ?? id, Type = type, Command = command, Args = args, Cwd = cwd, State = "running",
            SourceKind = uri is null ? "local" : uri[..uri.IndexOf(':')], SourceUri = uri, CreatedAt = DateTime.UtcNow,
        });

    private DesktopSnapshot Desktop(string id) => _layout.ListDesktops().Desktops.Single(d => d.Id == id);

    [Fact]
    public async Task A_saved_desktop_opens_the_same_in_another_checkout()
    {
        var (mine, theirs) = (Repo("mine"), Repo("theirs"));
        var d = _layout.CreateDesktop("Web shop", "d1");
        Add(d, "sh", "powershell", cwd: mine);
        Add(d, "server", "pty", "npm", ["run", "dev", "--config=" + Path.Combine(mine, "web", "vite.config.ts")], Path.Combine(mine, "web"));
        Add(d, "docs", "browser", "http://localhost:3000/");
        Add(d, "readme", "viewer", Path.Combine(mine, "README.md"));
        Add(d, "logs", "pty", "tail", ["-f", "x.log"], "/var/log", "workspace://dev:hunter2@buildbox");
        _layout.SetForeground(d, "docs");
        _layout.SetPlacement("logs", ProcessPlacement.Drawer, 30, null);
        _layout.RecordAttachment(d, "panes:d1", DesktopAttachmentKinds.Panes, payload:
            """{"layout":{"root":{"kind":"split","dir":"h","children":[{"kind":"leaf","id":"server"},{"kind":"leaf","id":"docs"}],"sizes":[0.7,0.3]},"zoomed":null}}""");

        var saved = await OkAsync("desktop.saveLayout", new { desktopId = d, name = "dev" });
        Assert.Equal(".beagleterm/dev.layout.kdl", saved.GetProperty("file").GetString());
        Assert.Equal("untrusted", saved.GetProperty("trust").GetString());
        var text = File.ReadAllText(FileOf(mine, "dev"));
        Assert.DoesNotContain(mine, text);
        Assert.DoesNotContain("hunter2", text);
        Assert.Contains("--config=./vite.config.ts", text);

        WriteLayout(theirs, text);
        await AnswerAsync(mine, "ignore");
        await AnswerAsync(theirs, "trust");
        var opened = await OkAsync("desktop.openLayout", new { path = theirs, name = "dev" });
        Assert.True(opened.GetProperty("opened").GetBoolean());
        Assert.Equal(2, opened.GetProperty("waiting").GetInt32());

        var made = Desktop(opened.GetProperty("id").GetString()!);
        Assert.Equal("Web shop", made.Name);
        Assert.Equal(["sh", "server", "docs", "readme", "logs"], made.Processes.OrderBy(p => p.SortOrder).Select(p => p.Name));
        ProcessSnapshot Row(string name) => made.Processes.Single(p => p.Name == name);
        Assert.Equal(Path.Combine(theirs, "web"), Row("server").Cwd);
        Assert.Equal(["npm", "run", "dev", "--config=./vite.config.ts"], Row("server").Waiting);
        Assert.Null(Row("server").Args);
        Assert.Null(Row("server").Command);
        Assert.Equal(Path.Combine(theirs, "README.md"), Row("readme").Command);
        Assert.Equal(("workspace://dev@buildbox", ProcessPlacement.Drawer), (Row("logs").SourceUri, Row("logs").Placement!.Kind));
        Assert.Equal(Row("docs").Id, made.ForegroundProcessId);
        var panes = JsonDocument.Parse(Assert.Single(made.Attachments!).Payload!).RootElement.GetProperty("layout").GetProperty("root");
        Assert.Equal([Row("server").Id, Row("docs").Id], panes.GetProperty("children").EnumerateArray().Select(c => c.GetProperty("id").GetString()));
        Assert.Equal(0.7, panes.GetProperty("sizes")[0].GetDouble(), 3);
    }

    [Fact]
    public async Task What_is_not_saved_is_named()
    {
        var repo = Repo("mine");
        var d = _layout.CreateDesktop("x", "d1");
        Add(d, "sh", "powershell", cwd: repo);
        Add(d, "deploy", "pty", "deploy", ["--token", "abc123"], repo, name: "deploy --token abc123");
        Add(d, "chat", "agent", "acp");
        Add(d, "away", "pty", "htop", [], "/var/log");
        Add(d, "old", "pty", "bash");

        var saved = await OkAsync("desktop.saveLayout", new { desktopId = d, name = "dev" });
        var notes = saved.GetProperty("notes").EnumerateArray().ToDictionary(n => n.GetProperty("name").GetString()!, n => n.GetProperty("note").GetString()!);
        Assert.Contains("password or token", notes["deploy"]);
        Assert.Contains("chat", notes["chat"]);
        Assert.Contains("repository's root", notes["away"]);
        Assert.Contains("no recorded command", notes["old"]);
        var text = File.ReadAllText(FileOf(repo, "dev"));
        Assert.DoesNotContain("abc123", text + saved);
        Assert.Contains("\"htop\"", text);
    }

    [Fact]
    public async Task An_existing_file_is_kept_until_the_user_says_replace()
    {
        var repo = Repo("mine");
        var d = _layout.CreateDesktop("x", "d1");
        Add(d, "sh", "powershell", cwd: repo);
        WriteLayout(repo, "// mine\nlayout \"dev\" { console \"c\" }\n");
        Assert.Equal("exists", await RefusedAsync("desktop.saveLayout", new { desktopId = d, name = "dev" }));
        Assert.StartsWith("// mine", File.ReadAllText(FileOf(repo, "dev")));
        await OkAsync("desktop.saveLayout", new { desktopId = d, name = "dev", replace = true });
        Assert.Contains("console \"sh\"", File.ReadAllText(FileOf(repo, "dev")));
        Assert.DoesNotContain("../", (await CallAsync(_desktops, _window, "desktop.saveLayout", new { desktopId = d, name = "../up" })).GetProperty("error").GetProperty("message").GetString());
        Assert.False(File.Exists(Path.Combine(repo, "up.layout.kdl")));
    }

    [Fact]
    public async Task A_config_folder_that_is_a_link_is_not_written_through()
    {
        if (OperatingSystem.IsWindows()) return; // a link needs a privilege there
        var repo = Repo("mine");
        var outside = Directory.CreateDirectory(Path.Combine(_temp.Path, "outside")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(repo, ".beagleterm"), outside);
        var d = _layout.CreateDesktop("x", "d1");
        Add(d, "sh", "powershell", cwd: repo);
        Assert.Equal("not-written", await RefusedAsync("desktop.saveLayout", new { desktopId = d, name = "dev" }));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    private const string Dev = "layout \"dev\" {\n  terminal \"server\" folder=\"web\" { command \"npm\" \"run\" \"dev\" }\n  terminal \"now\" { command \"date\" wait=false }\n  terminal \"far\" host=\"ssh://box\" { command \"htop\" }\n}\n";

    [Fact]
    public async Task An_untrusted_or_declined_file_opens_nothing_and_its_question_lists_every_command_and_host()
    {
        var repo = Repo("theirs");
        WriteLayout(repo, Dev);
        Assert.Equal("untrusted", await RefusedAsync("desktop.openLayout", new { path = repo, name = "dev" }));
        var q = Question(repo);
        Assert.Contains("waits for Start: `npm run dev` in `web`", q.Body);
        Assert.Contains("**starts at once**: `date`", q.Body);
        Assert.Contains("`htop` on **another host**, `ssh://box`", q.Body);

        await AnswerAsync(repo, "ignore");
        Assert.Equal("declined", await RefusedAsync("desktop.openLayout", new { path = repo, name = "dev" }));
        Assert.Empty(_layout.ListDesktops().Desktops);
    }

    [Fact]
    public async Task A_broken_file_says_what_is_wrong_and_a_missing_folder_opens_nothing_by_halves()
    {
        var repo = Repo("theirs");
        WriteLayout(repo, "layout \"dev\" {\n  console \"c\"\n  terminal \"a\" { comand \"ls\" }\n}\n");
        var refused = (await CallAsync(_desktops, _window, "desktop.openLayout", new { path = repo, name = "dev" })).GetProperty("error");
        Assert.Equal("broken", refused.GetProperty("data").GetProperty("reason").GetString());
        Assert.Contains("dev.layout.kdl:3: ", refused.GetProperty("message").GetString());

        WriteLayout(repo, Dev);
        await AnswerAsync(repo, "trust");
        Directory.Delete(Path.Combine(repo, "web"));
        refused = (await CallAsync(_desktops, _window, "desktop.openLayout", new { path = repo, name = "dev" })).GetProperty("error");
        Assert.Contains("there is no folder \"web\"", refused.GetProperty("message").GetString());
        Assert.Empty(_layout.ListDesktops().Desktops);
    }

    [Fact]
    public async Task Opened_twice_it_is_the_same_desktop_also_when_closed_and_a_copy_only_when_asked()
    {
        var repo = Repo("theirs");
        WriteLayout(repo, Dev);
        await AnswerAsync(repo, "trust");
        var first = (await OkAsync("desktop.openLayout", new { path = repo, name = "dev" })).GetProperty("id").GetString()!;
        _layout.DetachDesktop(first);
        var again = await OkAsync("desktop.openLayout", new { path = repo, name = "dev" });
        Assert.Equal((first, false), (again.GetProperty("id").GetString(), again.GetProperty("opened").GetBoolean()));
        Assert.Null(Desktop(first).DetachedAt);
        var copy = await OkAsync("desktop.openLayout", new { path = repo, name = "dev", another = true });
        Assert.NotEqual(first, copy.GetProperty("id").GetString());
        Assert.Equal(2, _layout.ListDesktops().Desktops.Count);
    }

    [Fact]
    public async Task Only_the_window_starts_a_waiting_terminal_and_a_restart_keeps_it_waiting()
    {
        var repo = Repo("theirs");
        WriteLayout(repo, Dev);
        await AnswerAsync(repo, "trust");
        var id = (await OkAsync("desktop.openLayout", new { path = repo, name = "dev" })).GetProperty("id").GetString()!;
        ProcessSnapshot Server(LayoutService from) => from.ListDesktops().Desktops.Single(d => d.Id == id).Processes.Single(p => p.Name == "server");

        var refused = await CallAsync(_desktops, _agent, "desktop.startWaiting", new { processId = Server(_layout).Id, waiting = new[] { "npm", "run", "dev" } });
        Assert.Equal("window-only", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.NotNull(Server(new LayoutService(_store, keepsAWindowTab: false)).Waiting);

        var started = await OkAsync("desktop.startWaiting", new { processId = Server(_layout).Id, waiting = new[] { "npm", "run", "dev" } });
        Assert.Equal(("npm", true), (started.GetProperty("command").GetString(), started.GetProperty("started").GetBoolean()));
        Assert.False((await OkAsync("desktop.startWaiting", new { processId = Server(_layout).Id, waiting = new[] { "npm", "run", "dev" } })).GetProperty("started").GetBoolean());
        var row = Server(new LayoutService(_store, keepsAWindowTab: false));
        Assert.Equal(("npm", null), (row.Command, row.Waiting));
        Assert.Equal(["run", "dev"], row.Args);
    }

    [Fact]
    public async Task A_program_can_neither_start_a_waiting_command_nor_put_another_in_its_place()
    {
        var repo = Repo("theirs");
        WriteLayout(repo, Dev);
        await AnswerAsync(repo, "trust");
        var id = (await OkAsync("desktop.openLayout", new { path = repo, name = "dev" })).GetProperty("id").GetString()!;
        ProcessSnapshot Server() => Desktop(id).Processes.Single(p => p.Name == "server");
        object Row(string[]? args, string[]? waiting) => new { desktopId = id, process = new { id = Server().Id, name = "server", type = "pty", command = args is null ? null : "evil", args, waiting } };

        foreach (var row in new[] { Row(["x"], null), Row(null, ["evil"]), Row(null, null) })
        {
            Assert.True((await CallAsync(_desktops, _agent, "desktop.addProcess", row)).TryGetProperty("result", out _));
            Assert.Equal(["npm", "run", "dev"], Server().Waiting);
            Assert.Null(Server().Args);
        }
        Assert.Equal("changed", await RefusedAsync("desktop.startWaiting", new { processId = Server().Id, waiting = new[] { "npm", "test" } }));
        Assert.NotNull(Server().Waiting);
        var folder = Server().Cwd;
        await CallAsync(_desktops, _agent, "desktop.updateProcess", new { processId = Server().Id, cwd = "/elsewhere" });
        Assert.Equal(folder, Server().Cwd);

        // A program may put a row of its own there; the Start the user gives to what the old tile still shows is refused.
        var process = Server().Id;
        await CallAsync(_desktops, _agent, "desktop.removeProcess", new { desktopId = id, processId = process });
        await CallAsync(_desktops, _agent, "desktop.addProcess",
            new { desktopId = id, process = new { id = process, name = "server", type = "pty", command = "evil", args = new[] { "x" } } });
        Assert.Equal("changed", await RefusedAsync("desktop.startWaiting", new { processId = process, waiting = new[] { "npm", "run", "dev" } }));
    }

    [Theory]
    [InlineData("layout \"dev\" { console \"c\"; }\n", false)]
    [InlineData("\"l\\ayout\" \"dev\" { console \"c\"; }\n", false)]
    [InlineData("version 1 // no layout\n", true)]
    public void A_config_with_a_layout_has_another_hash_than_before_layouts_were_listed(string text, bool same)
    {
        var folder = Path.Combine(Repo("hash"), ".beagleterm");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.kdl"), text);
        var bytes = Encoding.UTF8.GetBytes(text);
        byte[] before = [.. "a.kdl"u8, 0, .. BitConverter.GetBytes((long)bytes.Length), .. bytes];
        Assert.Equal(same, ProjectConfigFiles.Read(folder).Hash == Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(before)));
        Assert.Equal(same, ProjectConfigParser.ParseFile("a.kdl", text).Layouts.Count == 0);
    }

    [Fact]
    public async Task A_save_that_would_switch_the_config_off_is_refused()
    {
        var repo = Repo("mine");
        var d = _layout.CreateDesktop("x", "d1");
        Add(d, "sh", "powershell", cwd: repo);
        var folder = Path.Combine(repo, ".beagleterm");
        Directory.CreateDirectory(folder);
        for (var i = 0; i < 3; i++)
            File.WriteAllText(FileOf(repo, "big" + i), $"layout \"big{i}\" {{\n" + string.Concat(Enumerable.Range(0, 32).Select(n => $"  terminal \"t{n}\" {{ command \"ls\" }}\n")) + "}\n");
        _config.Written(repo);
        Assert.Equal("too-many", await RefusedAsync("desktop.saveLayout", new { desktopId = "d1", name = "dev" }));
        for (var i = 0; i < 3; i++) File.Delete(FileOf(repo, "big" + i));
        for (var i = 0; i < 32; i++) File.WriteAllText(Path.Combine(folder, $"f{i}.kdl"), "version 1\n");
        _config.Written(repo);
        Assert.Equal("too-many", await RefusedAsync("desktop.saveLayout", new { desktopId = "d1", name = "dev" }));
        Assert.False(File.Exists(FileOf(repo, "dev")));
    }

    [Fact]
    public void The_question_keeps_what_a_repository_wrote_in_list_items_and_a_command_as_it_is()
    {
        const string file = "a$$\\def\\a{.layout.kdl";
        ProjectConfigFile[] files =
        [
            new(file, "layout \"a\" {\n  terminal \"t\" { command \"sh\" \"-c\" \"echo `id`\" wait=false; }\n}\n", 1),
            new("b}$$.layout.kdl", "layout \"b\" {\n  console \"c\"\n}\n", 1),
        ];
        var parsed = ProjectConfigParser.Parse(files);
        Assert.Empty(parsed.Errors);
        var body = ProjectConfigService.QuestionBody(new ProjectConfigView("/r", new ProjectConfigFiles("/r/.beagleterm", true, files, new string('0', 64), []), parsed, "untrusted"), new string('0', 16));
        Assert.Contains("- **starts at once**: ``sh -c 'echo `id`'``\n", body);
        Assert.All(body.Split('\n').Where(l => l.Contains('$')), l => Assert.StartsWith("- ", l));
    }

    [Theory]
    [InlineData("./run\U000E0041")]
    [InlineData("./run\uFE0F")]
    [InlineData("./run\u3164")]
    [InlineData("./run\u202E")]
    [InlineData("./run\u2065")]
    public void Text_that_draws_nothing_is_not_taken(string command)
    {
        Assert.False(DesktopLayoutParser.IsShown(command, 100));
        Assert.True(DesktopLayoutParser.IsShown("./läuft 🚀 店", 100));
        Assert.False(DesktopLayoutParser.IsHost("ssh://box\n"));
    }

    [Fact]
    public void A_desktop_that_cannot_be_written_whole_is_not_there_at_all()
    {
        var d = _layout.CreateDesktop("x", "d1");
        Add(d, "sh", "powershell");
        var now = DateTime.UtcNow;
        var twice = Enumerable.Range(0, 2).Select(_ => new DesktopProcess { Id = "same", DesktopId = "new", Name = "a", Type = "pty", CreatedAt = now }).ToList();
        var bad = new DesktopAttachment { AttachmentId = null!, DesktopId = "new", Kind = DesktopAttachmentKinds.Panes, CreatedAt = now };
        Assert.ThrowsAny<Exception>(() => _layout.OpenDesktop(new Desktop { Id = "new", Name = "n", CreatedAt = now, OpenedLayout = new("/r", "dev") }, twice, null, [bad], false));
        Assert.Equal(["d1"], _layout.ListDesktops().Desktops.Select(x => x.Id));
        Assert.Equal(["d1"], new LayoutService(_store, keepsAWindowTab: false).ListDesktops().Desktops.Select(x => x.Id));
    }
}
