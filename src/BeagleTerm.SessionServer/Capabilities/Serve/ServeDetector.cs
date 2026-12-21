using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.Serve;

/// <summary>What the detector may ask of the host it runs on. A test seam: tests name the programs a host has.</summary>
internal sealed record ServeHost(bool IsWindows, Func<string, bool> HasProgram, Func<int> FreePort)
{
    /// <summary>This host: its OS, its PATH (as a spawn would search it) and a free loopback port.</summary>
    public static ServeHost Current { get; } = new(OperatingSystem.IsWindows(), OnPath, FreeLoopbackPort);

    private static bool OnPath(string program) =>
        Path.IsPathRooted(BeagleTerm.Acp.AgentExecutableResolver.Resolve(program));

    /// <summary>A port nothing listens on now, chosen by the OS. A race with another binder is the server's own error to show.</summary>
    internal static int FreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }
}

/// <summary>
/// Decides what a file or a folder on this host can be served with (<c>serve.detect</c>, docs/features/serve.md):
/// a static server for a page a browser renders, and one entry per runnable command the folder's web-app config
/// names. The window and the CLI only show and start what this answers — neither parses a config.
///
/// <para>
/// Bounded and contained: only named files directly in the folder are read (no walk below it), each capped at
/// <see cref="MaxConfigBytes"/>, and a config that is a link is skipped, never followed out of the folder. The one
/// look above the folder is for a lockfile's EXISTENCE (a workspace package's package manager is decided at its
/// repository root), at most <see cref="MaxAncestors"/> levels and never its contents.
/// </para>
/// </summary>
internal static class ServeDetector
{
    internal const int MaxConfigBytes = 256 * 1024;
    internal const int MaxCommands = 80;
    internal const int MaxProjects = 8;
    internal const int MaxAncestors = 6;
    internal const int MaxNameChars = 100;
    internal const int MaxShellLineChars = 1000;

    /// <summary>Files a browser renders as a page.</summary>
    internal static readonly string[] PageExtensions = [".html", ".htm", ".xhtml", ".svg"];

    /// <summary>The names that usually start a server, in the order they are offered; everything else follows in the config's order.</summary>
    internal static readonly string[] ServeOrder = ["dev", "start", "serve", "watch", "preview", "develop", "storybook", "web", "runserver"];

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        MaxDepth = 32,
    };

    private static readonly Regex ProcfileLine = new(@"^([A-Za-z0-9_.-]+):\s*(\S.*)$", RegexOptions.Compiled);
    /// <summary>A module-level <c>name = FastAPI(</c> / <c>name = Flask(</c>: the app object a server is pointed at.</summary>
    private static readonly Regex PythonApp = new(@"^([A-Za-z_][A-Za-z0-9_]*)\s*(?::[^=\n]*)?=\s*(FastAPI|Flask)\s*\(", RegexOptions.Compiled | RegexOptions.Multiline);
    /// <summary>The Rust web servers a binary crate is unmistakably one of, by its dependency table.</summary>
    private static readonly Regex RustWebDependency = new(@"^\s*(axum|actix-web|rocket|warp|poem|salvo)\s*=", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex MakeTarget = new(@"^(dev|serve|watch|start|run|preview)\s*:(?!=)", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>Lockfiles, in the order they decide: the first found in the folder or above it names the package manager.</summary>
    private static readonly (string File, string Manager)[] Lockfiles =
    [
        ("pnpm-lock.yaml", "pnpm"), ("pnpm-workspace.yaml", "pnpm"), ("yarn.lock", "yarn"), ("bun.lockb", "bun"),
        ("bun.lock", "bun"), ("package-lock.json", "npm"), ("npm-shrinkwrap.json", "npm"),
    ];

    /// <summary>
    /// The answer for <paramref name="path"/>: absolute, an existing file or folder. Throws
    /// <see cref="ArgumentException"/> for a path that is not absolute and <see cref="FileNotFoundException"/> for
    /// one that does not exist — what the handler answers as invalid params.
    /// </summary>
    public static ServeDetectResponse Detect(string path, ServeHost host)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("An absolute path is required", nameof(path));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.Length == 0) full = Path.GetFullPath(path);

        var notes = new List<string>();
        if (File.Exists(full))
        {
            var dir = Path.GetDirectoryName(full) ?? full;
            var page = IsPage(full) ? Static(dir, Path.GetFileName(full), host) : null;
            return new ServeDetectResponse(full, dir, false, page, [], notes);
        }
        if (!Directory.Exists(full)) throw new FileNotFoundException("No such file or folder", full);

        var folder = FolderName(full);
        var commands = new List<ServeCommand>();
        var manager = PackageManager(full, notes, out var packageJson);
        using var packageDoc = packageJson;
        var scripts = PackageScripts(packageJson, manager, folder, commands);
        DenoTasks(full, folder, commands, notes);
        if (!scripts) FrameworkCommands(full, manager, folder, commands);
        Procfile(full, folder, host, commands, notes);
        Django(full, folder, host, commands);
        PythonWeb(full, folder, host, commands, notes);
        DotnetWeb(full, folder, commands, notes);
        Cargo(full, folder, commands, notes);
        Makefile(full, folder, commands, notes);

        var ordered = Order(commands).Take(MaxCommands).ToList();
        if (commands.Count > MaxCommands) notes.Add($"Only the first {MaxCommands} commands are listed");
        var index = File.Exists(Path.Combine(full, "index.html")) ? "index.html"
            : File.Exists(Path.Combine(full, "index.htm")) ? "index.htm" : null;
        var staticServer = index is null ? null : Static(full, null, host);
        return new ServeDetectResponse(full, full, true, staticServer, ordered, notes);
    }

    /// <summary>
    /// Whether a launched command is one of the servers this detector offers for <paramref name="cwd"/>: the static
    /// server's shape (<c>python -m http.server</c>, <c>npx serve</c>, on any port, since its port is chosen each time),
    /// or a serve-like command the folder's own configuration lists, exactly. The daemon asks it before booking a
    /// launched command as a server; asking the detector, not the caller, is what keeps a build from being booked as one.
    /// </summary>
    internal static bool IsServer(string? cwd, string? program, IReadOnlyList<string>? args, ServeHost host)
    {
        if (program is null) return false;
        var a = args ?? [];
        // The module or package must come first: with python's -c, or npx's -p / --call, what follows is someone
        // else's argv, and any code could be dressed as a server. Only py's version pick and npx's --yes may precede it.
        if (program is "python" or "python3" or "py")
        {
            var rest = program == "py" && a.Count > 0 && a[0].StartsWith("-3", StringComparison.Ordinal) ? a.Skip(1).ToList() : a;
            if (rest.Count >= 2 && rest[0] == "-m" && rest[1] == "http.server") return true;
        }
        if (program == "npx" && a.SkipWhile(x => x is "--yes" or "-y").FirstOrDefault() == "serve") return true;
        if (string.IsNullOrEmpty(cwd) || !Path.IsPathFullyQualified(cwd) || !Directory.Exists(cwd)) return false;
        try
        {
            return Detect(cwd, host).Commands.Any(c => c.ServeLike
                && string.Equals(BeagleTerm.SessionServer.ActivityClassifier.ProgramName(c.Command), program, StringComparison.OrdinalIgnoreCase)
                && c.Args.SequenceEqual(a, StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal static bool IsPage(string path) =>
        PageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    // ---- static ------------------------------------------------------------------------------

    /// <summary>
    /// The static server for <paramref name="dir"/>, in a fixed order of what the host has: Python's http.server (the
    /// <c>py</c> launcher first on Windows, where <c>python3</c> is often the Store's stub), else <c>npx serve</c>.
    /// Bound to loopback on a port chosen now. <paramref name="file"/> is the page the URL opens; null for the index.
    /// </summary>
    internal static ServeStatic Static(string dir, string? file, ServeHost host)
    {
        var port = host.FreePort();
        var url = $"http://127.0.0.1:{port}/" + (file is null ? "" : Uri.EscapeDataString(file));
        var title = $"static · {FolderName(dir)}";
        var label = file is null ? "Serve folder (static)" : $"Serve {file}";
        var p = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string[][] candidates = host.IsWindows
            ? [["py", "-3", "-m", "http.server", p, "--bind", "127.0.0.1"], ["python3", "-m", "http.server", p, "--bind", "127.0.0.1"],
               ["python", "-m", "http.server", p, "--bind", "127.0.0.1"], ["npx", "--yes", "serve", "-l", $"tcp://127.0.0.1:{p}", "."]]
            : [["python3", "-m", "http.server", p, "--bind", "127.0.0.1"], ["python", "-m", "http.server", p, "--bind", "127.0.0.1"],
               ["npx", "--yes", "serve", "-l", $"tcp://127.0.0.1:{p}", "."]];
        foreach (var argv in candidates)
        {
            if (!host.HasProgram(argv[0])) continue;
            return new ServeStatic("static", label, argv[0], argv[1..], string.Join(' ', argv), title, port, url);
        }
        return new ServeStatic("static", label, null, [], "", title, port, url,
            Reason: "This host has no static web server: install Python 3, or Node.js for npx serve");
    }

    // ---- package.json ------------------------------------------------------------------------

    /// <summary>The package manager for a folder: a lockfile here or above, else package.json's packageManager, else npm.</summary>
    internal static string PackageManager(string dir, List<string> notes, out JsonDocument? packageJson)
    {
        packageJson = null;
        if (ReadConfig(dir, "package.json", notes) is { } text)
        {
            try { packageJson = JsonDocument.Parse(text, JsonOptions); }
            catch (JsonException) { notes.Add("package.json is not valid JSON: its scripts are not listed"); }
        }
        var at = new DirectoryInfo(dir);
        for (var level = 0; at is not null && level <= MaxAncestors; level++, at = at.Parent)
        {
            foreach (var (file, manager) in Lockfiles)
                if (File.Exists(Path.Combine(at.FullName, file))) return manager;
            // A repository's root is as far as a workspace goes.
            if (Directory.Exists(Path.Combine(at.FullName, ".git")) || File.Exists(Path.Combine(at.FullName, ".git"))) break;
        }
        if (packageJson?.RootElement is { ValueKind: JsonValueKind.Object } root
            && root.TryGetProperty("packageManager", out var pm) && pm.ValueKind == JsonValueKind.String
            && pm.GetString() is { } named)
        {
            var name = named.Split('@')[0];
            if (name is "pnpm" or "yarn" or "bun" or "npm") return name;
        }
        return "npm";
    }

    /// <summary>One entry per package.json script, run by the folder's package manager. True when it had any.</summary>
    private static bool PackageScripts(JsonDocument? packageJson, string manager, string folder, List<ServeCommand> commands)
    {
        if (packageJson?.RootElement is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("scripts", out var scripts) || scripts.ValueKind != JsonValueKind.Object)
            return false;
        var any = false;
        foreach (var script in scripts.EnumerateObject())
        {
            if (script.Value.ValueKind != JsonValueKind.String || !IsName(script.Name)) continue;
            any = true;
            var argv = RunScript(manager, script.Name);
            commands.Add(Entry($"package.json:{script.Name}", script.Name, "package.json", argv, folder, IsServeLike(script.Name)));
        }
        return any;
    }

    /// <summary>
    /// How a package manager runs a script. The short form (<c>pnpm dev</c>) only for the serve names, which no
    /// manager uses for a command of its own other than <c>start</c>, which each runs as the script; <c>run</c> otherwise.
    /// </summary>
    internal static string[] RunScript(string manager, string script)
    {
        var shortForm = IsServeLike(script) && script is not ("runserver" or "web");
        return manager switch
        {
            "bun" => ["bun", "run", script],
            "npm" => script == "start" ? ["npm", "start"] : ["npm", "run", script],
            _ => shortForm ? [manager, script] : [manager, "run", script],
        };
    }

    /// <summary>A package's binary, as the folder's package manager runs one.</summary>
    internal static string[] Exec(string manager, params string[] tool) => manager switch
    {
        "pnpm" => ["pnpm", "exec", .. tool],
        "yarn" => ["yarn", .. tool],
        "bun" => ["bunx", .. tool],
        _ => ["npx", .. tool],
    };

    /// <summary>A framework config with no scripts to run it: the framework's own dev and preview commands.</summary>
    private static void FrameworkCommands(string dir, string manager, string folder, List<ServeCommand> commands)
    {
        (string Prefix, string Tool, string[] Verbs)[] frameworks =
        [
            ("vite.config", "vite", ["", "preview"]),
            ("next.config", "next", ["dev", "start"]),
            ("astro.config", "astro", ["dev", "preview"]),
            ("nuxt.config", "nuxt", ["dev", "preview"]),
        ];
        foreach (var (prefix, tool, verbs) in frameworks)
        {
            if (!HasConfigNamed(dir, prefix)) continue;
            foreach (var verb in verbs)
            {
                var argv = verb.Length == 0 ? Exec(manager, tool) : Exec(manager, tool, verb);
                var label = verb.Length == 0 ? "dev" : verb;
                commands.Add(Entry($"{prefix}:{label}", $"{label} ({tool})", $"{prefix}.*", argv, folder, serveLike: true));
            }
        }
    }

    private static bool HasConfigNamed(string dir, string prefix)
    {
        foreach (var ext in new[] { ".js", ".mjs", ".cjs", ".ts", ".mts", ".cts" })
            if (File.Exists(Path.Combine(dir, prefix + ext))) return true;
        return false;
    }

    // ---- deno --------------------------------------------------------------------------------

    private static void DenoTasks(string dir, string folder, List<ServeCommand> commands, List<string> notes)
    {
        foreach (var name in new[] { "deno.json", "deno.jsonc" })
        {
            if (ReadConfig(dir, name, notes) is not { } text) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(text, JsonOptions); }
            catch (JsonException) { notes.Add($"{name} is not valid JSON: its tasks are not listed"); continue; }
            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object
                    || !doc.RootElement.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Object) continue;
                foreach (var task in tasks.EnumerateObject())
                {
                    if (task.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Object) || !IsName(task.Name)) continue;
                    commands.Add(Entry($"{name}:{task.Name}", task.Name, name, ["deno", "task", task.Name], folder, IsServeLike(task.Name)));
                }
            }
            return;
        }
    }

    // ---- Procfile, Django, FastAPI/Flask, .NET, Cargo, make -------------------------------------------------

    /// <summary>A Procfile's process types. Each is a shell line by definition, so it runs under the host's shell.</summary>
    private static void Procfile(string dir, string folder, ServeHost host, List<ServeCommand> commands, List<string> notes)
    {
        if (ReadConfig(dir, "Procfile", notes) is not { } text) return;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (ProcfileLine.Match(line) is not { Success: true } m) continue;
            var (name, shellLine) = (m.Groups[1].Value, m.Groups[2].Value.Trim());
            if (!IsName(name) || shellLine.Length > MaxShellLineChars) continue;
            string[] argv = host.IsWindows ? ["cmd.exe", "/d", "/s", "/c", shellLine] : ["sh", "-c", shellLine];
            commands.Add(new ServeCommand($"Procfile:{name}", name, "Procfile", argv[0], argv[1..], shellLine,
                $"{name} · {folder}", IsServeLike(name)));
        }
    }

    /// <summary>A Django project: <c>manage.py runserver</c>, through uv or poetry when the project uses one.</summary>
    private static void Django(string dir, string folder, ServeHost host, List<ServeCommand> commands)
    {
        if (!File.Exists(Path.Combine(dir, "manage.py"))) return;
        string[] python = host.IsWindows && host.HasProgram("py") ? ["py", "-3"]
            : host.IsWindows ? ["python"] : ["python3"];
        string[] argv = File.Exists(Path.Combine(dir, "uv.lock")) ? ["uv", "run", "python", "manage.py", "runserver"]
            : File.Exists(Path.Combine(dir, "poetry.lock")) ? ["poetry", "run", "python", "manage.py", "runserver"]
            : [.. python, "manage.py", "runserver"];
        commands.Add(Entry("django:runserver", "runserver", "manage.py", argv, folder, serveLike: true));
    }

    /// <summary>The modules a Python web app's object is looked for in: named files directly in the folder, never a walk.</summary>
    internal static readonly string[] PythonAppModules = ["main.py", "app.py", "server.py", "wsgi.py", "asgi.py"];

    /// <summary>
    /// A FastAPI or Flask app, only where it is unmistakable: <c>pyproject.toml</c> depends on the framework AND one of
    /// <see cref="PythonAppModules"/> directly in the folder defines the app object at module level
    /// (<c>app = FastAPI()</c>). Each found object is one entry — <c>uvicorn module:app --reload</c> or
    /// <c>flask --app module:app run --debug</c> — through uv or poetry when the project uses one, else the host's
    /// Python with <c>-m</c>. A dependency with no app object in those files (a factory, a package layout) is not
    /// guessed at.
    /// </summary>
    private static void PythonWeb(string dir, string folder, ServeHost host, List<ServeCommand> commands, List<string> notes)
    {
        if (ReadConfig(dir, "pyproject.toml", notes) is not { } pyproject) return;
        var fastapi = DeclaresPythonDependency(pyproject, "fastapi");
        var flask = DeclaresPythonDependency(pyproject, "flask");
        if (!fastapi && !flask) return;
        string[] runner = File.Exists(Path.Combine(dir, "uv.lock")) ? ["uv", "run"]
            : File.Exists(Path.Combine(dir, "poetry.lock")) ? ["poetry", "run"] : [];
        string[] python = host.IsWindows && host.HasProgram("py") ? ["py", "-3"] : host.IsWindows ? ["python"] : ["python3"];
        foreach (var file in PythonAppModules)
        {
            if (!File.Exists(Path.Combine(dir, file)) || ReadConfig(dir, file, notes) is not { } source) continue;
            var module = Path.GetFileNameWithoutExtension(file);
            foreach (Match m in PythonApp.Matches(source))
            {
                var (name, framework) = (m.Groups[1].Value, m.Groups[2].Value);
                var target = $"{module}:{name}";
                if (framework == "FastAPI" && fastapi)
                {
                    string[] argv = runner.Length > 0 ? [.. runner, "uvicorn", target, "--reload"] : [.. python, "-m", "uvicorn", target, "--reload"];
                    commands.Add(Entry($"uvicorn:{target}", $"dev (uvicorn {target})", file, argv, folder, serveLike: true));
                }
                else if (framework == "Flask" && flask)
                {
                    string[] argv = runner.Length > 0 ? [.. runner, "flask", "--app", target, "run", "--debug"]
                        : [.. python, "-m", "flask", "--app", target, "run", "--debug"];
                    commands.Add(Entry($"flask:{target}", $"dev (flask {target})", file, argv, folder, serveLike: true));
                }
            }
        }
    }

    /// <summary>
    /// Whether a pyproject.toml names <paramref name="package"/> as a dependency: a PEP 621 requirement string
    /// (<c>"fastapi[standard]>=0.110"</c>) or a Poetry table key (<c>fastapi = "^0.110"</c>). A bare mention elsewhere
    /// (a description, a URL) is not one.
    /// </summary>
    internal static bool DeclaresPythonDependency(string pyproject, string package)
    {
        var name = Regex.Escape(package);
        return Regex.IsMatch(pyproject, $@"[""']{name}(\s*[\[<>=!~;]|\s*[""'])", RegexOptions.IgnoreCase)
            || Regex.IsMatch(pyproject, $@"^\s*{name}\s*=", RegexOptions.IgnoreCase | RegexOptions.Multiline);
    }

    /// <summary>An ASP.NET project file in the folder: <c>dotnet watch run</c> and <c>dotnet run</c>.</summary>
    private static void DotnetWeb(string dir, string folder, List<ServeCommand> commands, List<string> notes)
    {
        var projects = new List<string>();
        foreach (var file in SafeEnumerate(dir, "*.csproj").Take(MaxProjects))
        {
            var name = Path.GetFileName(file);
            if (ReadConfig(dir, name, notes) is not { } text) continue;
            if (text.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Microsoft.NET.Sdk.BlazorWebAssembly", StringComparison.OrdinalIgnoreCase))
                projects.Add(name);
        }
        foreach (var project in projects)
        {
            string[] scope = projects.Count > 1 ? ["--project", project] : [];
            var suffix = projects.Count > 1 ? $" ({Path.GetFileNameWithoutExtension(project)})" : "";
            commands.Add(Entry($"dotnet:watch:{project}", "watch run" + suffix, project, ["dotnet", "watch", .. scope, "run"], folder, serveLike: true));
            commands.Add(Entry($"dotnet:run:{project}", "run" + suffix, project, ["dotnet", "run", .. scope], folder, serveLike: false));
        }
    }

    /// <summary>
    /// A Rust web project, only where it is unmistakable: cargo-leptos metadata, a Trunk.toml, a Dioxus.toml
    /// (<c>dx serve</c>), or a single binary crate — <c>src/main.rs</c>, no <c>[workspace]</c> — that depends on a web
    /// server framework (axum, actix-web, rocket, warp, poem, salvo): <c>cargo run</c>. A workspace root or a library
    /// is not guessed at: which member serves is the project's to say.
    /// </summary>
    private static void Cargo(string dir, string folder, List<ServeCommand> commands, List<string> notes)
    {
        if (ReadConfig(dir, "Cargo.toml", notes) is not { } text) return;
        var leptos = text.Contains("metadata.leptos", StringComparison.Ordinal);
        var trunk = File.Exists(Path.Combine(dir, "Trunk.toml"));
        var dioxus = File.Exists(Path.Combine(dir, "Dioxus.toml"));
        if (leptos)
            commands.Add(Entry("cargo:leptos-watch", "watch (leptos)", "Cargo.toml", ["cargo", "leptos", "watch"], folder, serveLike: true));
        if (trunk)
            commands.Add(Entry("trunk:serve", "serve (trunk)", "Trunk.toml", ["trunk", "serve"], folder, serveLike: true));
        if (dioxus)
            commands.Add(Entry("dioxus:serve", "serve (dioxus)", "Dioxus.toml", ["dx", "serve"], folder, serveLike: true));
        if (leptos || trunk || dioxus) return;
        if (Regex.IsMatch(text, @"^\s*\[workspace\]", RegexOptions.Multiline)) return;
        if (!File.Exists(Path.Combine(dir, "src", "main.rs"))) return;
        if (RustWebDependency.Match(text) is { Success: true } web)
            commands.Add(Entry("cargo:run", $"run ({web.Groups[1].Value})", "Cargo.toml", ["cargo", "run"], folder, serveLike: true));
    }

    /// <summary>Makefile targets named for serving: dev, serve, watch, start, run, preview.</summary>
    private static void Makefile(string dir, string folder, List<ServeCommand> commands, List<string> notes)
    {
        foreach (var name in new[] { "GNUmakefile", "makefile", "Makefile" })
        {
            if (ReadConfig(dir, name, notes) is not { } text) continue;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in MakeTarget.Matches(text))
            {
                var target = m.Groups[1].Value;
                if (seen.Add(target))
                    commands.Add(Entry($"make:{target}", target, name, ["make", target], folder, serveLike: true));
            }
            return;
        }
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static ServeCommand Entry(string id, string label, string source, string[] argv, string folder, bool serveLike)
    {
        var display = string.Join(' ', argv.Select(QuoteForDisplay));
        return new ServeCommand(id, label, source, argv[0], argv[1..], display, $"{display} · {folder}", serveLike);
    }

    private static string QuoteForDisplay(string arg) =>
        arg.Length == 0 || arg.Any(char.IsWhiteSpace) ? "\"" + arg.Replace("\"", "\\\"") + "\"" : arg;

    /// <summary>Serve-like first, in <see cref="ServeOrder"/>; then the rest in the order they were found.</summary>
    internal static IEnumerable<ServeCommand> Order(IReadOnlyList<ServeCommand> commands) =>
        commands.Select((c, i) => (c, i))
            .OrderBy(x => x.c.ServeLike ? 0 : 1)
            .ThenBy(x => x.c.ServeLike ? Rank(x.c.Label) : 0)
            .ThenBy(x => x.i)
            .Select(x => x.c);

    private static int Rank(string label)
    {
        var first = label.Split(' ', 2)[0];
        var at = Array.IndexOf(ServeOrder, first);
        return at < 0 ? ServeOrder.Length : at;
    }

    internal static bool IsServeLike(string name) => ServeOrder.Contains(name, StringComparer.Ordinal)
        || name.StartsWith("dev:", StringComparison.Ordinal) || name.StartsWith("serve:", StringComparison.Ordinal)
        || name.StartsWith("start:", StringComparison.Ordinal) || name.StartsWith("watch:", StringComparison.Ordinal);

    /// <summary>A name that can be passed as one argument and shown in a menu: no control characters, bounded.</summary>
    private static bool IsName(string name) =>
        name.Length is > 0 and <= MaxNameChars && !name.Any(char.IsControl) && !name.StartsWith('-');

    internal static string FolderName(string dir)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
        return string.IsNullOrEmpty(name) ? dir : name;
    }

    private static IEnumerable<string> SafeEnumerate(string dir, string pattern)
    {
        try { return Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// The text of <paramref name="name"/> directly in <paramref name="dir"/>, or null: absent, a link (never followed
    /// out of the folder), larger than <see cref="MaxConfigBytes"/>, or unreadable — the last three each noted.
    /// </summary>
    internal static string? ReadConfig(string dir, string name, List<string> notes)
    {
        var info = new FileInfo(Path.Combine(dir, name));
        try
        {
            if (!info.Exists) return null;
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                notes.Add($"{name} is a link and was not followed");
                return null;
            }
            if (info.Length > MaxConfigBytes)
            {
                notes.Add($"{name} is larger than {MaxConfigBytes / 1024} KB and was not read");
                return null;
            }
            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // Read at most one byte past the cap: a file that grew after the length check is still refused.
            var buffer = new byte[MaxConfigBytes + 1];
            var read = 0;
            while (read < buffer.Length && stream.Read(buffer, read, buffer.Length - read) is var n and > 0) read += n;
            if (read > MaxConfigBytes)
            {
                notes.Add($"{name} is larger than {MaxConfigBytes / 1024} KB and was not read");
                return null;
            }
            return new UTF8Encoding(false).GetString(buffer, 0, read).TrimStart('﻿');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add($"{name} could not be read");
            return null;
        }
    }
}
