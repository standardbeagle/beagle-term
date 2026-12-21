using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.Serve;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// <c>serve.detect</c>'s decisions (docs/features/serve.md): which commands a web-app folder offers, run by which tool,
/// in which order; the static server for a page; and the bounds on what it reads.
/// </summary>
public sealed class ServeDetectorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("beagle-serve-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static ServeHost Host(params string[] programs) => new(false, p => programs.Contains(p), () => 8123);

    private string Folder(string name, params (string File, string Text)[] files)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        foreach (var (file, text) in files)
        {
            var path = Path.Combine(dir, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        return dir;
    }

    private const string Scripts = """{ "name": "web", "scripts": { "build": "vite build", "dev": "vite", "lint": "eslint .", "start": "node server.js" } }""";

    private static ServeCommand Cmd(ServeDetectResponse r, string label) => Assert.Single(r.Commands, c => c.Label == label);

    [Theory]
    [InlineData("python3", new[] { "-m", "http.server", "41234", "--bind", "127.0.0.1" }, true)]
    [InlineData("py", new[] { "-3", "-m", "http.server", "41234" }, true)]
    [InlineData("npx", new[] { "--yes", "serve", "-l", "tcp://127.0.0.1:41234", "." }, true)]
    [InlineData("python3", new[] { "-m", "pytest" }, false)]
    [InlineData("python3", new[] { "http.server" }, false)]
    [InlineData("npx", new[] { "vitest" }, false)]
    [InlineData("dotnet", new[] { "build" }, false)]
    // Evasions: anything after python's -c, or a package npx swaps in, is not the server whatever follows.
    [InlineData("python3", new[] { "-c", "import os; os.system('make')", "-m", "http.server" }, false)]
    [InlineData("python3", new[] { "-u", "-m", "http.server", "8000" }, false)]
    [InlineData("py", new[] { "-c", "x", "-m", "http.server" }, false)]
    [InlineData("npx", new[] { "-p", "some-build-tool", "serve" }, false)]
    [InlineData("npx", new[] { "--package=some-build-tool", "serve" }, false)]
    [InlineData("npx", new[] { "-c", "make all", "serve" }, false)]
    [InlineData("npx", new[] { "-y", "serve", "-l", "8000" }, true)]
    public void IsServer_KnowsTheStaticServerOnAnyPort(string program, string[] args, bool server) =>
        Assert.Equal(server, ServeDetector.IsServer(null, program, args, Host()));

    [Fact]
    public void IsServer_TakesAServeLikeCommandTheFolderLists_ExactlyAndNothingElse()
    {
        var dir = Folder("web", ("package.json", Scripts), ("pnpm-lock.yaml", ""));
        Assert.True(ServeDetector.IsServer(dir, "pnpm", ["dev"], Host()));
        Assert.False(ServeDetector.IsServer(dir, "pnpm", ["run", "build"], Host()));  // listed, but not serve-like
        Assert.False(ServeDetector.IsServer(dir, "pnpm", ["dev", "--", "extra"], Host())); // not what the folder says
        Assert.False(ServeDetector.IsServer(Path.Combine(_root, "missing"), "pnpm", ["dev"], Host()));
    }

    [Fact]
    public void PackageJson_WithAPnpmLockfile_RunsScriptsWithPnpm_ServeLikeFirst()
    {
        var dir = Folder("web", ("package.json", Scripts), ("pnpm-lock.yaml", ""));

        var r = ServeDetector.Detect(dir, Host());

        Assert.True(r.IsDirectory);
        Assert.Equal(["dev", "start", "build", "lint"], r.Commands.Select(c => c.Label));
        var dev = Cmd(r, "dev");
        Assert.Equal("pnpm", dev.Command);
        Assert.Equal(["dev"], dev.Args);
        Assert.Equal("pnpm dev", dev.Display);
        Assert.Equal("pnpm dev · web", dev.Title);
        Assert.Equal("package.json", dev.Source);
        Assert.True(dev.ServeLike);
        Assert.Equal("pnpm run build", Cmd(r, "build").Display);
        Assert.False(Cmd(r, "build").ServeLike);
        Assert.Null(r.Static);
    }

    [Theory]
    [InlineData("yarn.lock", "yarn dev", "yarn run build")]
    [InlineData("bun.lockb", "bun run dev", "bun run build")]
    [InlineData("bun.lock", "bun run dev", "bun run build")]
    [InlineData("package-lock.json", "npm run dev", "npm run build")]
    public void PackageJson_TheLockfileNamesThePackageManager(string lockfile, string dev, string build)
    {
        var dir = Folder("app", ("package.json", Scripts), (lockfile, ""));

        var r = ServeDetector.Detect(dir, Host());

        Assert.Equal(dev, Cmd(r, "dev").Display);
        Assert.Equal(build, Cmd(r, "build").Display);
    }

    [Fact]
    public void PackageJson_NpmStart_IsNpmStart()
    {
        var dir = Folder("app", ("package.json", Scripts), ("package-lock.json", ""));
        Assert.Equal("npm start", Cmd(ServeDetector.Detect(dir, Host()), "start").Display);
    }

    [Fact]
    public void PackageJson_WithoutALockfile_UsesThePackageManagerField_ElseNpm()
    {
        var named = Folder("named", ("package.json", """{ "packageManager": "pnpm@9.1.0", "scripts": { "dev": "vite" } }"""));
        var bare = Folder("bare", ("package.json", """{ "scripts": { "dev": "vite" } }"""));

        Assert.Equal("pnpm dev", Cmd(ServeDetector.Detect(named, Host()), "dev").Display);
        Assert.Equal("npm run dev", Cmd(ServeDetector.Detect(bare, Host()), "dev").Display);
    }

    [Fact]
    public void WorkspacePackage_TakesThePackageManagerFromItsRepositoryRoot_AndListsOnlyItsOwnScripts()
    {
        Folder("repo", ("package.json", """{ "workspaces": ["packages/*"], "scripts": { "build:all": "turbo build" } }"""),
            ("yarn.lock", ""), (".git/HEAD", "ref: refs/heads/main"));
        var package = Folder(Path.Combine("repo", "packages", "site"), ("package.json", """{ "scripts": { "dev": "next dev" } }"""));

        var r = ServeDetector.Detect(package, Host());

        Assert.Equal("yarn dev", Assert.Single(r.Commands).Display);
        Assert.Equal("yarn dev · site", r.Commands[0].Title);
    }

    [Fact]
    public void MonorepoRoot_ListsTheRootsScripts_NotEachPackages()
    {
        var root = Folder("mono", ("package.json", """{ "workspaces": ["packages/*"], "scripts": { "dev": "turbo dev" } }"""),
            ("pnpm-workspace.yaml", "packages: ['packages/*']"), ("packages/a/package.json", """{ "scripts": { "storybook": "sb" } }"""));

        var r = ServeDetector.Detect(root, Host());

        Assert.Equal(["dev"], r.Commands.Select(c => c.Label));
        Assert.Equal("pnpm dev", r.Commands[0].Display);
    }

    [Fact]
    public void LockfileSearch_StopsAtTheRepositoryRoot()
    {
        Folder("outer", ("pnpm-lock.yaml", ""));
        var inner = Folder(Path.Combine("outer", "proj"), ("package.json", """{ "scripts": { "dev": "vite" } }"""), (".git/HEAD", ""));

        Assert.Equal("npm run dev", Cmd(ServeDetector.Detect(inner, Host()), "dev").Display);
    }

    [Fact]
    public void DenoJsonc_TasksRunWithDenoTask_CommentsAllowed()
    {
        var dir = Folder("deno", ("deno.jsonc", """
            {
              // the dev server
              "tasks": { "dev": "deno run -A main.ts", "check": { "command": "deno check ." }, },
            }
            """));

        var r = ServeDetector.Detect(dir, Host());

        Assert.Equal(["dev", "check"], r.Commands.Select(c => c.Label));
        Assert.Equal("deno task dev", r.Commands[0].Display);
        Assert.Equal("deno.jsonc", r.Commands[0].Source);
    }

    [Fact]
    public void ViteConfigWithoutScripts_OffersViteDevAndPreview_ThroughThePackageManager()
    {
        var npm = Folder("vite-npm", ("vite.config.ts", "export default {}"), ("package.json", """{ "name": "x" }"""));
        var pnpm = Folder("vite-pnpm", ("vite.config.mjs", "export default {}"), ("pnpm-lock.yaml", ""));

        var a = ServeDetector.Detect(npm, Host());
        Assert.Equal(["npx vite", "npx vite preview"], a.Commands.Select(c => c.Display));
        Assert.All(a.Commands, c => Assert.True(c.ServeLike));
        Assert.Equal(["pnpm exec vite", "pnpm exec vite preview"], ServeDetector.Detect(pnpm, Host()).Commands.Select(c => c.Display));
    }

    [Fact]
    public void FrameworkConfig_WithScripts_LeavesTheScriptsAsTheAnswer()
    {
        var dir = Folder("next", ("next.config.js", "module.exports = {}"), ("package.json", """{ "scripts": { "dev": "next dev" } }"""));

        Assert.Equal(["npm run dev"], ServeDetector.Detect(dir, Host()).Commands.Select(c => c.Display));
    }

    [Fact]
    public void Django_ManagePy_RunsRunserver_ThroughUvWhenTheProjectUsesIt()
    {
        var plain = Folder("dj", ("manage.py", "#!/usr/bin/env python"), ("pyproject.toml", "[project]\nname='x'"));
        var uv = Folder("dj-uv", ("manage.py", ""), ("uv.lock", ""));

        Assert.Equal("python3 manage.py runserver", Cmd(ServeDetector.Detect(plain, Host()), "runserver").Display);
        Assert.Equal("uv run python manage.py runserver", Cmd(ServeDetector.Detect(uv, Host()), "runserver").Display);
        var windows = new ServeHost(true, p => p == "py", () => 1);
        Assert.Equal("py -3 manage.py runserver", Cmd(ServeDetector.Detect(plain, windows), "runserver").Display);
    }

    [Fact]
    public void DotnetWebProject_OffersWatchRun_AndAPlainLibraryOffersNothing()
    {
        var web = Folder("api", ("Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>"""));
        var lib = Folder("lib", ("Lib.csproj", """<Project Sdk="Microsoft.NET.Sdk"></Project>"""));

        var r = ServeDetector.Detect(web, Host());
        Assert.Equal(["dotnet watch run", "dotnet run"], r.Commands.Select(c => c.Display));
        Assert.True(r.Commands[0].ServeLike);
        Assert.Empty(ServeDetector.Detect(lib, Host()).Commands);
    }

    [Fact]
    public void TwoDotnetWebProjects_EachIsNamed()
    {
        var dir = Folder("two", ("A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"/>"), ("B.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"/>"));

        Assert.Contains(ServeDetector.Detect(dir, Host()).Commands, c => c.Display == "dotnet watch --project B.csproj run");
    }

    [Fact]
    public void Makefile_ListsOnlyTheServeTargets_NotVariables()
    {
        var dir = Folder("mk", ("Makefile", "dev := 1\nbuild:\n\tcc\ndev:\n\t./run\nserve: build\n\tpython -m http.server\n"));

        Assert.Equal(["make dev", "make serve"], ServeDetector.Detect(dir, Host()).Commands.Select(c => c.Display));
    }

    [Fact]
    public void Procfile_EachProcessTypeRunsUnderTheShell_WebFirst()
    {
        var dir = Folder("pf", ("Procfile", "worker: celery -A app worker\nweb: gunicorn app:app --bind 0.0.0.0:$PORT\n"));

        var r = ServeDetector.Detect(dir, Host());

        Assert.Equal(["web", "worker"], r.Commands.Select(c => c.Label));
        Assert.Equal("sh", r.Commands[0].Command);
        Assert.Equal(["-c", "gunicorn app:app --bind 0.0.0.0:$PORT"], r.Commands[0].Args);
    }

    [Fact]
    public void Cargo_ABinaryCrateOnAWebServer_RunsWithCargoRun_ButNotAWorkspaceOrALibrary()
    {
        var axum = Folder("axum", ("Cargo.toml", "[package]\nname='api'\n[dependencies]\naxum = \"0.7\"\ntokio = { version = \"1\" }\n"), ("src/main.rs", "fn main(){}"));
        var actix = Folder("actix", ("Cargo.toml", "[package]\nname='a'\n[dependencies]\nactix-web = \"4\"\n"), ("src/main.rs", "fn main(){}"));
        var lib = Folder("axum-lib", ("Cargo.toml", "[package]\nname='l'\n[dependencies]\naxum = \"0.7\"\n"), ("src/lib.rs", ""));
        var workspace = Folder("ws", ("Cargo.toml", "[workspace]\nmembers=['api']\n[workspace.dependencies]\naxum = \"0.7\"\n"), ("src/main.rs", ""));
        var dioxus = Folder("dx", ("Cargo.toml", "[package]\nname='d'\n[dependencies]\ndioxus = \"0.6\"\n"), ("Dioxus.toml", ""), ("src/main.rs", ""));
        var mention = Folder("mention", ("Cargo.toml", "[package]\nname='m'\ndescription = \"not axum = really\"\n"), ("src/main.rs", ""));

        var run = Assert.Single(ServeDetector.Detect(axum, Host()).Commands);
        Assert.Equal(("cargo run", "run (axum)", true), (run.Display, run.Label, run.ServeLike));
        Assert.Equal("run (actix-web)", Assert.Single(ServeDetector.Detect(actix, Host()).Commands).Label);
        Assert.Empty(ServeDetector.Detect(lib, Host()).Commands);
        Assert.Empty(ServeDetector.Detect(workspace, Host()).Commands);
        Assert.Empty(ServeDetector.Detect(mention, Host()).Commands);
        Assert.Equal("dx serve", Assert.Single(ServeDetector.Detect(dioxus, Host()).Commands).Display);
    }

    [Fact]
    public void FastApi_FromPyproject_RunsUvicornOnTheAppObject_ThroughUvWhenTheProjectUsesIt()
    {
        const string pep621 = "[project]\nname='api'\ndependencies = [\"fastapi[standard]>=0.110\", \"pydantic\"]\n";
        var plain = Folder("fastapi", ("pyproject.toml", pep621), ("main.py", "from fastapi import FastAPI\n\napp = FastAPI()\n"));
        var uv = Folder("fastapi-uv", ("pyproject.toml", pep621), ("uv.lock", ""), ("main.py", "api: FastAPI = FastAPI(title='x')\n"));

        var c = Assert.Single(ServeDetector.Detect(plain, Host()).Commands);
        Assert.Equal(("uvicorn:main:app", "python3 -m uvicorn main:app --reload", "main.py", true), (c.Id, c.Display, c.Source, c.ServeLike));
        Assert.Equal("uv run uvicorn main:api --reload", Assert.Single(ServeDetector.Detect(uv, Host()).Commands).Display);
        var windows = new ServeHost(true, p => p == "py", () => 1);
        Assert.Equal("py -3 -m uvicorn main:app --reload", Assert.Single(ServeDetector.Detect(plain, windows).Commands).Display);
    }

    [Fact]
    public void Flask_FromPoetryDependencies_RunsFlaskOnTheAppObject()
    {
        var dir = Folder("flask", ("pyproject.toml", "[tool.poetry.dependencies]\npython = \"^3.12\"\nFlask = \"^3.0\"\n"),
            ("poetry.lock", ""), ("app.py", "from flask import Flask\napp = Flask(__name__)\n"));
        Assert.Equal("poetry run flask --app app:app run --debug", Assert.Single(ServeDetector.Detect(dir, Host()).Commands).Display);
    }

    [Fact]
    public void PythonWeb_IsNotGuessed_WithoutBothTheDependencyAndAModuleLevelAppObject()
    {
        // A factory (no module-level object), a package layout, a framework only mentioned, or an app object of a
        // framework the project does not depend on: nothing is offered.
        var factory = Folder("factory", ("pyproject.toml", "[project]\ndependencies=['flask']\n"), ("app.py", "def create_app():\n    app = Flask(__name__)\n    return app\n"));
        var package = Folder("pkg", ("pyproject.toml", "[project]\ndependencies=['fastapi']\n"), ("src/api/main.py", "app = FastAPI()\n"));
        var mentioned = Folder("mention", ("pyproject.toml", "[project]\ndescription='a fastapi tutorial'\n"), ("main.py", "app = FastAPI()\n"));
        var other = Folder("other", ("pyproject.toml", "[project]\ndependencies=['flask']\n"), ("main.py", "app = FastAPI()\n"));
        foreach (var dir in new[] { factory, package, mentioned, other })
            Assert.Empty(ServeDetector.Detect(dir, Host()).Commands);
    }

    [Fact]
    public void PythonWeb_AModuleThatIsALink_IsNotFollowed()
    {
        var outside = Folder("outside", ("main.py", "app = FastAPI()\n"));
        var dir = Folder("linked", ("pyproject.toml", "[project]\ndependencies=['fastapi']\n"));
        try { File.CreateSymbolicLink(Path.Combine(dir, "main.py"), Path.Combine(outside, "main.py")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; } // no symlink privilege (Windows)
        var r = ServeDetector.Detect(dir, Host());
        Assert.Empty(r.Commands);
        Assert.Contains(r.Notes, n => n.Contains("main.py is a link", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("dependencies = [\"fastapi>=0.1\"]", true)]
    [InlineData("dependencies = ['fastapi']", true)]
    [InlineData("dependencies = [\"fastapi ; python_version>'3.8'\"]", true)]
    [InlineData("fastapi = \"^0.110\"", true)]
    [InlineData("dependencies = [\"fastapi-users>=1\"]", false)]
    [InlineData("description = \"built on fastapi\"", false)]
    public void DeclaresPythonDependency_MatchesARequirement_NotAMention(string toml, bool expected) =>
        Assert.Equal(expected, ServeDetector.DeclaresPythonDependency(toml, "fastapi"));

    [Fact]
    public void Cargo_OnlyWhenUnmistakable()
    {
        var leptos = Folder("leptos", ("Cargo.toml", "[package]\nname='x'\n[package.metadata.leptos]\nsite-root='target/site'\n"));
        var trunk = Folder("trunk", ("Cargo.toml", "[package]\nname='y'\n"), ("Trunk.toml", ""));
        var plain = Folder("cli", ("Cargo.toml", "[package]\nname='z'\n"), ("index.html", "<html/>"));

        Assert.Equal("cargo leptos watch", Assert.Single(ServeDetector.Detect(leptos, Host()).Commands).Display);
        Assert.Equal("trunk serve", Assert.Single(ServeDetector.Detect(trunk, Host()).Commands).Display);
        Assert.Empty(ServeDetector.Detect(plain, Host()).Commands);
    }

    [Fact]
    public void FolderWithIndexHtml_OffersTheStaticServer_OnTheChosenLoopbackPort()
    {
        var dir = Folder("site", ("index.html", "<h1>hi</h1>"));

        var s = ServeDetector.Detect(dir, Host("python3", "npx")).Static!;

        Assert.Equal("python3", s.Command);
        Assert.Equal(["-m", "http.server", "8123", "--bind", "127.0.0.1"], s.Args);
        Assert.Equal("http://127.0.0.1:8123/", s.Url);
        Assert.Equal("Serve folder (static)", s.Label);
        Assert.Equal("static · site", s.Title);
        Assert.Null(s.Reason);
    }

    [Fact]
    public void PageFile_IsServedFromItsFolder_AndTheUrlOpensThatPage()
    {
        var dir = Folder("pages", ("my page.html", "<p/>"), ("package.json", Scripts));

        var r = ServeDetector.Detect(Path.Combine(dir, "my page.html"), Host("npx"));

        Assert.False(r.IsDirectory);
        Assert.Equal(dir, r.Directory);
        Assert.Empty(r.Commands);
        Assert.Equal("npx", r.Static!.Command);
        Assert.Equal(["--yes", "serve", "-l", "tcp://127.0.0.1:8123", "."], r.Static.Args);
        Assert.Equal("http://127.0.0.1:8123/my%20page.html", r.Static.Url);
    }

    [Theory]
    [InlineData("chart.svg", true)]
    [InlineData("doc.HTM", true)]
    [InlineData("notes.md", false)]
    [InlineData("app.js", false)]
    public void OnlyPagesABrowserRendersAreStaticallyServed(string file, bool page)
    {
        var dir = Folder("f", (file, "x"));
        Assert.Equal(page, ServeDetector.Detect(Path.Combine(dir, file), Host("python3")).Static is not null);
    }

    [Fact]
    public void NoStaticServerOnTheHost_SaysWhatToInstall()
    {
        var dir = Folder("site", ("index.html", ""));

        var s = ServeDetector.Detect(dir, Host()).Static!;

        Assert.Null(s.Command);
        Assert.Contains("Python 3", s.Reason);
    }

    [Fact]
    public void OnWindows_ThePyLauncherIsPreferred()
    {
        var dir = Folder("site", ("index.html", ""));
        var windows = new ServeHost(true, p => p is "py" or "python3" or "python", () => 9000);

        Assert.Equal("py -3 -m http.server 9000 --bind 127.0.0.1", ServeDetector.Detect(dir, windows).Static!.Display);
    }

    [Fact]
    public void OversizedConfig_IsNotRead_AndSaysSo()
    {
        var big = "{ \"scripts\": { \"dev\": \"vite\" }, \"pad\": \"" + new string('x', ServeDetector.MaxConfigBytes) + "\" }";
        var dir = Folder("big", ("package.json", big));

        var r = ServeDetector.Detect(dir, Host());

        Assert.Empty(r.Commands);
        Assert.Contains(r.Notes, n => n.Contains("package.json is larger than"));
    }

    [Fact]
    public void InvalidJson_IsNoted_AndTheRestStillDetected()
    {
        var dir = Folder("broken", ("package.json", "{ \"scripts\": { "), ("Makefile", "dev:\n\trun\n"));

        var r = ServeDetector.Detect(dir, Host());

        Assert.Equal(["make dev"], r.Commands.Select(c => c.Display));
        Assert.Contains(r.Notes, n => n.Contains("not valid JSON"));
    }

    [Fact]
    public void ConfigThatIsALink_IsNotFollowedOutOfTheFolder()
    {
        if (OperatingSystem.IsWindows()) return; // creating a symlink needs a privilege a test host may not have
        var outside = Folder("outside", ("package.json", """{ "scripts": { "dev": "steal" } }"""));
        var dir = Folder("linked");
        File.CreateSymbolicLink(Path.Combine(dir, "package.json"), Path.Combine(outside, "package.json"));

        var r = ServeDetector.Detect(dir, Host());

        Assert.Empty(r.Commands);
        Assert.Contains(r.Notes, n => n.Contains("is a link"));
    }

    [Fact]
    public void ScriptNamesThatCouldBeReadAsFlags_AreNotOffered()
    {
        var dir = Folder("flags", ("package.json", """{ "scripts": { "--help": "x", "dev": "vite" } }"""));
        Assert.Equal(["dev"], ServeDetector.Detect(dir, Host()).Commands.Select(c => c.Label));
    }

    [Fact]
    public void ARelativeOrMissingPath_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => ServeDetector.Detect("relative/dir", Host()));
        Assert.Throws<FileNotFoundException>(() => ServeDetector.Detect(Path.Combine(_root, "nope"), Host()));
    }

    [Fact]
    public void AFolderThatIsNoWebRoot_HasNothingToServe()
    {
        var r = ServeDetector.Detect(Folder("plain", ("README.md", "hi")), Host("python3"));
        Assert.Empty(r.Commands);
        Assert.Null(r.Static);
    }
}
