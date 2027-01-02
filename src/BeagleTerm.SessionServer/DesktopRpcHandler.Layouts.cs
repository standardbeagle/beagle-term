using System.Text;
using BeagleTerm.Layout;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Desktop layouts as files (docs/features/desktop-layouts.md, model <c>desktop-layout-open</c>): <c>desktop.saveLayout</c> writes
/// a desktop's arrangement to <c>.beagleterm/&lt;name&gt;.layout.kdl</c>, <c>desktop.layouts</c> lists a repository's,
/// <c>desktop.openLayout</c> makes a desktop from one, and <c>desktop.startWaiting</c> is the user's Start on a waiting terminal.
///
/// <para>
/// A layout names programs to run, so it is part of the repository's config and is under its one trust question
/// (<see cref="ProjectConfigService"/>): nothing is made from a file the user has not trusted as it is now. All of it is
/// checked before anything is made, and the desktop is written whole (<see cref="LayoutService.OpenDesktop"/>). The daemon
/// starts nothing: a window that shows the desktop starts its terminals as any others, and a waiting one only after Start.
/// </para>
/// </summary>
internal sealed partial class DesktopRpcHandler
{
    /// <summary>This host's project config. Null on a daemon without one: the calls are then refused.</summary>
    internal ProjectConfigService? ProjectConfig { get; set; }

    private void RegisterLayouts()
    {
        Register("desktop.layouts", RpcWork.Plumbing, HandleLayouts);
        Register("desktop.saveLayout", RpcWork.Plumbing, HandleSaveLayout);
        Register("desktop.openLayout", RpcWork.Plumbing, HandleOpenLayout);
        Register("desktop.startWaiting", RpcWork.Plumbing, HandleStartWaiting);
    }

    /// <summary>A refusal in words for the user. <paramref name="details"/> has <c>reason</c> and what goes with it.</summary>
    private sealed class LayoutRefused(string message, object details) : Exception(message)
    {
        public object Details { get; } = details;
    }

    private static async Task AnswerAsync(ServerClient client, JsonRpcRequest request, Func<object> act, CancellationToken ct)
    {
        object reply;
        try { reply = act(); }
        catch (Invalid bad) { await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, bad.Message, bad.Details, ct); return; }
        catch (LayoutRefused no) { await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, no.Message, no.Details, ct); return; }
        if (!request.IsNotification) await client.WriteResponseAsync(request.Id, reply, ct);
    }

    /// <summary>
    /// The config of the repository a request is about: the one <c>path</c> is in, else the one <paramref name="desktop"/> was
    /// opened from or works in. Asks the trust question when it has no answer.
    /// </summary>
    private ProjectConfigView RepositoryOf(JsonRpcRequest r, DesktopSnapshot? desktop, string? hereUri)
    {
        var config = ProjectConfig ?? throw new LayoutRefused("This session server reads no project config", new { reason = "unavailable" });
        if (Text(r, "path", MaxFieldChars) is { } path)
        {
            if (!Path.IsPathRooted(path) || path.Any(char.IsControl)) throw new Invalid("Invalid 'path'");
            return config.ForPath(path) ?? throw new LayoutRefused("That folder is in no repository on this host", new { reason = "no-repo" });
        }
        if (desktop is null) throw new Invalid("Name a folder of the repository, or a desktop that works in it");
        IEnumerable<string?> folders = desktop.Processes.Where(p => HostOf(p, hereUri).Here)
            .OrderByDescending(p => p.Id == desktop.ForegroundProcessId).ThenBy(p => p.SortOrder).Select(DesktopLayoutSaver.FolderOf);
        foreach (var folder in folders.Prepend(desktop.OpenedLayout?.Root))
            if (folder is { Length: > 0 } && Path.IsPathRooted(folder) && config.ForPath(folder) is { } view) return view;
        throw new LayoutRefused("No terminal on this desktop is in a repository on the host that keeps the desktop", new { reason = "no-repo" });
    }

    private DesktopSnapshot? DesktopNamed(JsonRpcRequest r) =>
        OptionalId(r, "desktopId") is { } id
            ? _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Id == id) ?? throw new LayoutRefused("Unknown desktop", new { reason = "not-found" })
            : null;

    /// <summary>How rows name this host: null on the window's own computer, else the address its window reaches it by, if known.</summary>
    private string? HereUri(ServerClient client) => WorkStop?.OnWindowsComputer != false ? null : _feed.HostUriFor(client.Id);

    private (bool Here, string? Uri) HostOf(ProcessSnapshot p, string? hereUri)
    {
        var unnamed = string.IsNullOrEmpty(p.SourceUri) && p.SourceKind is null or "local";
        if (WorkStop?.OnWindowsComputer != false) return (unnamed, p.SourceUri);
        // On another host's daemon a row that names none is of the window's own computer, which a file cannot name.
        return unnamed ? (false, null) : (p.SourceUri == hereUri || WorkStop.ProvesOwn(p), p.SourceUri);
    }

    /// <summary>
    /// <c>desktop.layouts {path | desktopId}</c> → <c>{root, trust, layouts, errors}</c>: the layouts of one repository, each with
    /// what it would put on a desktop and the desktop it is open as. A config with no answer raises its question.
    /// </summary>
    private Task HandleLayouts(ServerClient client, JsonRpcRequest request, CancellationToken ct) => AnswerAsync(client, request, () =>
    {
        var view = RepositoryOf(request, DesktopNamed(request), HereUri(client));
        var desktops = _layout.ListDesktops().Desktops;
        return new
        {
            root = view.Root,
            trust = view.Trust,
            layouts = view.Parsed.Layouts.Select(l => new
            {
                layout = l.Wire(),
                open = desktops.FirstOrDefault(d => d.OpenedLayout == new Store.OpenedLayout(view.Root, l.Name)) is { } d
                    ? new { id = d.Id, name = d.Name, closed = d.DetachedAt is not null } : null,
            }).ToArray(),
            errors = view.Errors.Select(e => e.ToString()).ToArray(),
        };
    }, ct);

    /// <summary>
    /// <c>desktop.saveLayout {desktopId, name, path?, replace?}</c> → <c>{root, file, trust, notes}</c>. <c>notes</c> says what was
    /// left out and why. The file is a change to the config, so the repository's trust question is asked again.
    /// </summary>
    private Task HandleSaveLayout(ServerClient client, JsonRpcRequest request, CancellationToken ct) => AnswerAsync(client, request, () =>
    {
        var desktop = DesktopNamed(request) ?? throw new Invalid("Missing 'desktopId'");
        var name = Text(request, "name", ProjectConfigParser.MaxNameChars);
        if (name is null || !ProjectConfigParser.IsName(name) || name.StartsWith('.')) throw new Invalid("A layout's name takes letters, digits, - _ and . (at most 64)");
        var here = HereUri(client);
        var view = RepositoryOf(request, desktop, here);
        var file = name + DesktopLayoutFile.Extension;
        if (view.Parsed.Layouts.FirstOrDefault(l => l.Name == name) is { } other && other.File != file)
            throw new LayoutRefused($"{other.File} already has a layout of that name; choose another", new { reason = "name-taken", file = other.File });

        var saver = new DesktopLayoutSaver(view.Root, p => HostOf(p, here));
        var layout = saver.Save(desktop, name) ?? throw new LayoutRefused("Nothing on this desktop can be kept in a layout",
            new { reason = "empty", notes = saver.Notes });
        var text = DesktopLayoutWriter.Write(layout);
        // Read back by the reader that will open it: a file that could not be opened is never written.
        var check = ProjectConfigParser.ParseFile(file, text);
        if (check.Errors.Count > 0 || Encoding.UTF8.GetByteCount(text) > ProjectConfigFiles.MaxFileBytes)
        {
            ServerLog.Log($"desktop.saveLayout: what was written does not read back: {check.Errors.FirstOrDefault()}");
            throw new LayoutRefused("This desktop could not be written as a layout", new { reason = "unwritable" });
        }

        var relative = ProjectConfigFiles.DirectoryName + "/" + file;
        try
        {
            // No link on the way: the file lands in this repository or nowhere.
            var target = GitRpcHandler.ResolveContainedChild(view.Root, relative);
            if (File.Exists(target) && request.GetParam("replace") is not { ValueKind: System.Text.Json.JsonValueKind.True })
                throw new LayoutRefused($"{relative} exists already", new { reason = "exists", file = relative });
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            GitRpcHandler.ResolveContainedChild(view.Root, relative);
            // With this file in it the config must still be read, or saving would switch off every layout, or all of the config.
            var tooMany = !File.Exists(target) && Directory.EnumerateFiles(Path.GetDirectoryName(target)!, "*.kdl").Take(ProjectConfigFiles.MaxFiles).Count() == ProjectConfigFiles.MaxFiles
                ? $"{ProjectConfigFiles.DirectoryName}/ has {ProjectConfigFiles.MaxFiles} files already, and no more are read"
                : ProjectConfigParser.Parse([.. view.Files.Files.Where(f => f.Name != file), new ProjectConfigFile(file, text, text.Length)]).Layouts.All(l => l.File != file)
                    ? $"the layouts of a repository have at most {DesktopLayoutParser.MaxTilesInAll} entries in all" : null;
            if (tooMany is not null) throw new LayoutRefused($"Nothing was saved: {tooMany}", new { reason = "too-many" });
            AtomicFile.WriteAsync(target, async (stream, token) =>
            {
                if (stream is FileStream opened) GitRpcHandler.EnsureHandleRemainsContained(view.Root, opened.SafeFileHandle);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(text), token).ConfigureAwait(false);
            }, beforeReplace: null, followLinks: false).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ServerLog.Log($"desktop.saveLayout: not written ({ex.GetType().Name})");
            throw new LayoutRefused($"{relative} could not be written", new { reason = "not-written" });
        }
        ProjectConfig!.Written(view.Root);
        var now = ProjectConfig.ForPath(view.Root);
        ServerLog.Log($"desktop {desktop.Id}: saved as layout {name}");
        return new { root = view.Root, name, file = relative, trust = now?.Trust, notes = saver.Notes };
    }, ct);

    /// <summary>
    /// <c>desktop.openLayout {name, path | desktopId, another?}</c> → <c>{id, name, opened, waiting}</c>. <c>opened</c> is false when
    /// the layout is open already: that desktop is the answer, shown again if it was closed, and no program is started twice.
    /// </summary>
    private Task HandleOpenLayout(ServerClient client, JsonRpcRequest request, CancellationToken ct) => AnswerAsync(client, request, () =>
    {
        var name = Text(request, "name", ProjectConfigParser.MaxNameChars) ?? throw new Invalid("Missing 'name'");
        var hereUri = HereUri(client);
        // One view for the answer and the content: what is opened is the bytes that are trusted.
        var view = RepositoryOf(request, DesktopNamed(request), hereUri);
        if (view.Parsed.Layouts.FirstOrDefault(l => l.Name == name) is not { } layout)
        {
            string[] errors = [.. view.Errors.Select(e => e.ToString())];
            throw errors.Length > 0
                ? new LayoutRefused($"No layout \"{ProjectConfigParser.Clip(name)}\" could be read, and nothing was opened. {errors[0]}", new { reason = "broken", errors })
                : new LayoutRefused($"This repository has no layout \"{ProjectConfigParser.Clip(name)}\"",
                    new { reason = "not-found", layouts = view.Parsed.Layouts.Select(l => l.Name).ToArray() });
        }
        if (!view.Applies)
            throw new LayoutRefused(view.Trust == ProjectConfigService.TrustDeclined
                ? "You chose Ignore for this repository's BeagleTerm config, so nothing was opened. bctl project config --ask-again asks you again"
                : "Nothing was opened: this repository's BeagleTerm config waits for you to trust it. The question is in the window's Inbox",
                new { reason = view.Trust == ProjectConfigService.TrustDeclined ? "declined" : "untrusted", root = view.Root });
        if (DesktopLayoutRows.Missing(layout, view.Root) is { Count: > 0 } missing)
            throw new LayoutRefused("Nothing was opened. " + missing[0], new { reason = "broken", errors = missing });
        if (WorkStop?.OnWindowsComputer == false && hereUri is null)
            throw new LayoutRefused("Nothing was opened: no BeagleTerm window is connected to this host, so its terminals would not know where to start",
                new { reason = "no-window" });

        var another = request.GetParam("another") is { ValueKind: System.Text.Json.JsonValueKind.True };
        var desktops = _layout.ListDesktops().Desktops;
        if (desktops.Count >= MaxDesktops && (another || desktops.All(d => d.OpenedLayout != new Store.OpenedLayout(view.Root, name)))) throw new Invalid("Desktop limit reached", "too-many-desktops");
        var rows = DesktopLayoutRows.Of(layout, view.Root, hereUri, DateTime.UtcNow);
        var (id, added) = _layout.OpenDesktop(rows.Desktop, rows.Processes, layout.Columns, rows.Attachments, another);
        var shownAgain = !added && _layout.ReattachDesktop(id);
        if (added || shownAgain) Publish(added ? "create" : "reattach", client.Id, OriginRequestId(request), ForDesktop(id));
        ServerLog.Log($"layout {name}: {(added ? "opened as" : "already open as")} desktop {id}");
        var desktop = _layout.ListDesktops().Desktops.First(d => d.Id == id);
        return new { id, name = desktop.Name, opened = added, waiting = desktop.Processes.Count(p => p.Waiting is not null) };
    }, ct);

    /// <summary>
    /// <c>desktop.startWaiting {processId, waiting}</c> → <c>{started, command, args}</c>: the user pressed Start on the command they
    /// were shown (<c>waiting</c>); one that is no longer the row's is not started. A window's act only, as trusting is: a
    /// program that could start it would make the waiting worth nothing. Every window that shows the tile then runs its one start.
    /// </summary>
    private Task HandleStartWaiting(ServerClient client, JsonRpcRequest request, CancellationToken ct) => AnswerAsync(client, request, () =>
    {
        client.TryDeclareWindow(request);
        if (!client.IsWindow) throw new LayoutRefused("Only the user can start a waiting terminal, in the window", new { reason = "window-only" });
        var processId = Id(request, "processId");
        var shown = request.Params is { ValueKind: System.Text.Json.JsonValueKind.Object } p ? JsonArgs(p, "waiting") : null;
        if (shown is null) throw new Invalid("Missing 'waiting'");
        if (_layout.StartWaiting(processId, shown) is not { } at) throw new LayoutRefused("Unknown process", new { reason = "not-found" });
        if (at.Changed) throw new LayoutRefused("Nothing was started: the command is no longer the one shown here. Reload the window to see it", new { reason = "changed" });
        if (at.Started) Publish("startWaiting", client.Id, OriginRequestId(request), ForDesktop(at.DesktopId, ProcessField(processId)));
        var row = _layout.ListDesktops().Desktops.SelectMany(d => d.Processes).FirstOrDefault(p => p.Id == processId);
        return new { started = at.Started, command = row?.Command, args = row?.Args };
    }, ct);
}
