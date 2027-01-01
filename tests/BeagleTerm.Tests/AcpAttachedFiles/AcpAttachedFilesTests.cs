using System.Collections.Concurrent;
using System.Diagnostics;
using BeagleTerm.Acp;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.AcpAttachedFiles;

/// <summary>
/// A file the user attached to an /acp message, with the daemon's real store and <c>Fixtures/mock-acp.js</c>: a picture goes along
/// for an agent that takes pictures, and reading any attached file needs no question. Nothing else gains by being named in a message.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AcpAttachedFilesTests : IDisposable
{
    private static readonly TimeSpan Timeout = TestTimeouts.Hang;
    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5];
    private readonly TestTempDir _dir = TestTempDir.Create("acp-attached");
    private readonly PasteRpcHandler _store;

    public AcpAttachedFilesTests() => _store = new PasteRpcHandler(_dir.File("pasted-images"));

    public void Dispose() => _dir.Dispose();

    private string Attach(string name, byte[] bytes)
    {
        PasteUploads.Finish(_store, _store.Begin(name, bytes.Length)!, bytes);
        return Directory.EnumerateFiles(_dir.File("pasted-files"), name, SearchOption.AllDirectories).Single();
    }

    private static string Message(string text, params string[] paths) =>
        text + "\n\nAttached files:\n" + string.Join('\n', paths.Select(p => $"- {p} (\"{Path.GetFileName(p)}\", 13 B)"));

    private static string? MockCommand(string flags)
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ')) return null;
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"), Arguments = "--version",
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            });
            if (p is null || !p.WaitForExit(Timeout) || p.ExitCode != 0) return null;
        }
        catch { return null; }
        return $"node {script} {flags}".TrimEnd();
    }

    /// <summary>One chat: what its turns said, what the user was asked, and what was allowed without asking.</summary>
    private sealed class Chat : IAsyncDisposable
    {
        private readonly AcpService _service = new();
        private readonly System.Text.StringBuilder _text = new();
        private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<AcpAutoApproval> Allowed = new();
        public int Asked;
        public AcpService Service => _service;

        public static async Task<Chat> StartAsync(string flags, AcpPermissionLevel level, PasteRpcHandler store)
        {
            var command = MockCommand(flags);
            Skip.If(command is null, "Node or a space-free path unavailable");
            var chat = new Chat();
            chat._service.FindAttached = store.FindAttachedAsync;
            chat._service.DeltaReceived += (_, d) => { lock (chat._text) chat._text.Append(d); };
            chat._service.SessionIdle += (_, _) => chat._idle.TrySetResult();
            chat._service.PermissionAutoAnswered += (_, a) => chat.Allowed.Enqueue(a);
            chat._service.PermissionRequested += (id, json) =>
            {
                Interlocked.Increment(ref chat.Asked);
                using var asked = System.Text.Json.JsonDocument.Parse(json);
                chat._service.RespondPermission(id, asked.RootElement.GetProperty("requestId").GetString()!, "deny", cancelled: false);
            };
            await chat._service.CreateSessionAsync(null, AppContext.BaseDirectory, command, "files", sendInitialPrompt: false, permission: level).WaitAsync(Timeout);
            return chat;
        }

        public async Task<string> SayAsync(string prompt)
        {
            lock (_text) _text.Clear();
            _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await _service.SendMessageAsync("files", prompt).WaitAsync(Timeout);
            await _idle.Task.WaitAsync(Timeout);
            lock (_text) return _text.ToString();
        }

        public ValueTask DisposeAsync() => _service.DisposeAsync();
    }

    [SkippableFact]
    public async Task APicture_GoesAlong_WhenTheAgentTakesPictures()
    {
        var png = Attach("shot.png", Png);
        var text = Attach("notes.png", "not a picture at all"u8.ToArray());
        await using var chat = await Chat.StartAsync("--images", AcpPermissionLevel.Ask, _store);
        Assert.Equal("PICTURES image/png:13", await chat.SayAsync(Message("/pictures", png, text)));
    }

    [SkippableFact]
    public async Task AnAgentThatTakesNone_IsSentNone()
    {
        var png = Attach("shot.png", Png);
        await using var chat = await Chat.StartAsync("", AcpPermissionLevel.Ask, _store);
        Assert.Equal("PICTURES none", await chat.SayAsync(Message("/pictures", png)));
    }

    [SkippableFact]
    public async Task AModelThatTakesNone_GetsTheMessageWithoutThem()
    {
        var png = Attach("shot.png", Png);
        await using var chat = await Chat.StartAsync("--images --blind-model", AcpPermissionLevel.Ask, _store);
        Assert.Equal("PICTURES none", await chat.SayAsync(Message("/pictures", png)));
    }

    [SkippableTheory]
    [InlineData(AcpPermissionLevel.Ask)]
    [InlineData(AcpPermissionLevel.AcceptEdits)]
    [InlineData(AcpPermissionLevel.Review)]
    public async Task ReadingAnAttachedFile_IsAllowedWithoutAsking_AndRecorded(AcpPermissionLevel level)
    {
        var png = Attach("shot.png", Png);
        await using var chat = await Chat.StartAsync("", level, _store);
        Assert.Equal("ANSWER selected:allow", await chat.SayAsync(Message("/readfile " + png, png)));
        Assert.Equal(0, chat.Asked);
        Assert.Equal("you attached this file", Assert.Single(chat.Allowed).Reason);
        // Later in the chat too: the message that brought it is past.
        Assert.Equal("ANSWER selected:allow", await chat.SayAsync("/readfile " + png));
    }

    [SkippableFact]
    public async Task OnlyReadingIt_AndOnlyWhatWasAttached_GoesWithoutAsking()
    {
        var png = Attach("shot.png", Png);
        var other = Attach("other.png", Png);
        var outside = _dir.File("private.png");
        File.WriteAllBytes(outside, Png);
        await using var chat = await Chat.StartAsync("--images", AcpPermissionLevel.Ask, _store);

        Assert.Equal("ANSWER selected:deny", await chat.SayAsync(Message("/editfile " + png, png)));
        Assert.Equal("ANSWER selected:deny", await chat.SayAsync("/readfile " + other));
        // Named in the same words as an attachment, but not a file the user gave BeagleTerm.
        Assert.Equal("ANSWER selected:deny", await chat.SayAsync(Message("/readfile " + outside, outside)));
        Assert.Equal("PICTURES none", await chat.SayAsync(Message("/pictures", outside)));
        Assert.Equal(3, chat.Asked);
        Assert.Empty(chat.Allowed);
    }

    [SkippableTheory]
    [InlineData("""{"kind":"read","rawInput":{"path":"FILE","offset":1,"limit":20,"description":"look"}}""", true)]
    [InlineData("""{"kind":"read","locations":[{"path":"FILE"}]}""", false)]
    [InlineData("""{"kind":"read","rawInput":"cat /etc/hostname","locations":[{"path":"FILE"}]}""", false)]
    [InlineData("""{"kind":"read","rawInput":{"path":"FILE"},"locations":[{"path":"FILE"},{"path":"/etc/hostname"}]}""", false)]
    [InlineData("""{"kind":"read","rawInput":{"path":"FILE","include":"/etc/**"}}""", false)]
    [InlineData("""{"kind":"read","rawInput":{"path":"FILE","target":"/etc/hostname"}}""", false)]
    [InlineData("""{"kind":"read","rawInput":{"command":"cat FILE"}}""", false)]
    public async Task OnlyARequestThatNamesNothingElse_GoesWithoutAsking(string call, bool allowed)
    {
        var png = Attach("shot.png", Png);
        await using var chat = await Chat.StartAsync("", AcpPermissionLevel.Ask, _store);
        var asked = call.Replace("FILE", png.Replace("\\", "\\\\"));
        Assert.Equal(allowed ? "ANSWER selected:allow" : "ANSWER selected:deny", await chat.SayAsync(Message("/askfor " + asked, png)));
        Assert.Equal(allowed ? 0 : 1, chat.Asked);
    }

    /// <summary>Stopped while its files are still read: the agent never gets the prompt, and the next one works.</summary>
    [SkippableFact]
    public async Task APromptStoppedBeforeItWent_NeverReachesTheAgent()
    {
        var png = Attach("shot.png", Png);
        await using var chat = await Chat.StartAsync("--images", AcpPermissionLevel.Ask, _store);
        var (reading, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        chat.Service.FindAttached = async (path, picture, ct) =>
        {
            reading.TrySetResult();
            await go.Task.WaitAsync(Timeout, ct);
            return await _store.FindAttachedAsync(path, picture, ct);
        };

        var said = chat.SayAsync(Message("/pictures", png));
        await reading.Task.WaitAsync(Timeout);
        chat.Service.Abort("files");
        go.SetResult();

        Assert.Equal("", await said);
        Assert.Equal("PICTURES image/png:13", await chat.SayAsync(Message("/pictures", png)));
    }

    [Fact]
    public async Task TheStore_GivesOnlyItsOwnFiles()
    {
        var png = Attach("shot.png", Png);
        var outside = _dir.File("private.png");
        File.WriteAllBytes(outside, Png);
        Assert.NotNull((await _store.FindAttachedAsync(png, true, default))?.Picture);
        Assert.Null((await _store.FindAttachedAsync(png, false, default))!.Picture);
        Assert.Null(await _store.FindAttachedAsync(outside, true, default));
        Assert.Null(await _store.FindAttachedAsync(Path.Combine(_dir.File("pasted-files"), "..", "private.png"), true, default));
        Assert.Null(await _store.FindAttachedAsync("shot.png", true, default));
        Assert.Null(await _store.FindAttachedAsync(png + ".gone", true, default));
        if (OperatingSystem.IsWindows()) return;
        var link = Path.Combine(Path.GetDirectoryName(png)!, "link.png");
        File.CreateSymbolicLink(link, outside);
        Assert.Null(await _store.FindAttachedAsync(link, true, default));
    }

    [Fact]
    public void ThePaths_AreReadFromTheListAtTheEnd()
    {
        Assert.Equal(["/a b/x (1).png", @"C:\s\y.txt"],
            AcpAttachments.PathsIn("hi\n\nAttached files:\n- /a b/x (1).png (\"x (1).png\", 2 KB)\n- C:\\s\\y.txt (\"y.txt\", 3 B)"));
        Assert.Empty(AcpAttachments.PathsIn("nothing here"));
    }
}
