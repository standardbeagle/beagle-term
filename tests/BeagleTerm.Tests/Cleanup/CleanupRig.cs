using System.Text;
using System.Text.Json;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Cleanup;
using BeagleTerm.SessionServer.Lifetimes;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Cleanup;

/// <summary>
/// The disk clean-up on real files in a folder of its own, with a host whose processes the test makes up. Its clock is 30 hours ahead:
/// when a file changed can't be set, so what is made now is old.
/// </summary>
internal sealed class CleanupRig : ICleanupHost, IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("cleanup");

    public CleanupRig()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the disk is cleaned up on Linux only");
        Time = new FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(30));
        Directory.CreateDirectory(Temporary);
        Directory.CreateDirectory(Path.Combine(Data, "transcripts"));
        Settings = new CleanupSettings { Folders = [new(Temporary)] };
        Lifetimes = new LifetimeStore(Path.Combine(_dir, "lifetimes"));
        Duty = Server();
    }

    public FakeTimeProvider Time { get; }
    public CleanupSettings Settings { get; set; }
    public LifetimeStore Lifetimes { get; }
    public DiskCleanup Duty { get; private set; }
    public List<(string Path, string Why)> Flags { get; } = [];
    public long? Free { get; set; } = long.MaxValue;
    public bool Settled { get; set; } = true;

    public string Temporary => _dir.File("tmp");
    public string Data => _dir.File("data");
    public string Config => _dir.File("claude");
    /// <summary>The config folders of more accounts.</summary>
    public List<string> OtherConfigs { get; } = [];
    /// <summary>A link to a folder, in the test's own one.</summary>
    public string LinkTo(string folder, string name)
    {
        var link = _dir.File(name);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Directory.CreateSymbolicLink(link, folder);
        return link;
    }
    /// <summary>
    /// Mounts the projects folder for another account, as a bind mount does: another real path to the same folder and files. Making one needs
    /// root, so this is a second folder with the same files in it, whose paths are told to be the first one's. Returns its path.
    /// </summary>
    public string MountProjects(string account)
    {
        var (from, to) = (Path.Combine(Config, "projects"), Path.Combine(_dir.File(account), "projects"));
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var there = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(there)!);
            File.Copy(file, there);
            File.SetLastWriteTimeUtc(there, File.GetLastWriteTimeUtc(file));
        }
        _mounts[to] = from;
        OtherConfigs.Add(Path.GetDirectoryName(to)!);
        return to;
    }
    private readonly Dictionary<string, string> _mounts = [];
    private FileIdentity? WhatIs(string path)
    {
        foreach (var (to, from) in _mounts)
            if (path == to || path.StartsWith(to + "/", StringComparison.Ordinal)) path = from + path[to.Length..];
        return FileFacts.Of(path, follow: true)?.Identity;
    }
    public string Originals => _dir.File("originals");

    public DiskCleanup Server(string? mode = "auto") => new(this, () => Settings, new OpenThreads(() => [new(Data, Path.Combine(Data, "transcripts"))], () => [Config, .. OtherConfigs], WhatIs),
        new CleanupPlaces(_dir.File("disk-cleanup.json"), _dir.File("cleanups.json"), Originals), new LifetimeKeeper(Lifetimes, Time), Time, mode, () => Settled, _ => Free)
    { Unproven = (path, why) => Flags.Add((path, why)) };

    /// <summary>The server ends, and another takes up what it left.</summary>
    public void Restart(string? mode = "auto")
    {
        Duty.Dispose();
        Duty = Server(mode);
    }

    public void Dispose()
    {
        Duty?.Dispose();
        _dir.Dispose();
    }

    /// <summary>So many passes, one each ten minutes.</summary>
    public async Task<List<CleanupRecord>> PassAsync(int count = 1)
    {
        var done = new List<CleanupRecord>();
        for (var i = 0; i < count; i++)
        {
            done.AddRange(await Duty.PassAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang));
            Time.Advance(DiskCleanup.Interval);
        }
        return done;
    }

    /// <summary>What a pass would make of one path; null when it is not listed.</summary>
    public async Task<CleanupItem?> VerdictAsync(string path) =>
        (await Duty.LookAsync(fresh: true, CancellationToken.None).WaitAsync(TestTimeouts.Hang)).Items.FirstOrDefault(i => i.Path == path);

    // ---- transcripts ----

    public static string NewThread() => Guid.NewGuid().ToString();

    /// <summary>A text no compression makes small.</summary>
    public static string Output(int seed = 1, int bytes = 200_000)
    {
        var random = new byte[bytes / 2];
        new Random(seed).NextBytes(random);
        return Convert.ToHexString(random);
    }

    public static string Word(string text) => JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = text } });
    public static string Call(string id, string tool = "Bash") =>
        JsonSerializer.Serialize(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", id, name = tool, input = new { command = "make" } } } } });
    public static string Result(string id, string output) =>
        JsonSerializer.Serialize(new { type = "user", message = new { content = new[] { new { type = "tool_result", tool_use_id = id, content = output } } }, toolUseResult = new { stdout = output, interrupted = false } });

    /// <summary>A transcript with one long output in it.</summary>
    public string Transcript(string thread, string project = "-work-app", params string[] more)
    {
        var path = Path.Combine(Config, "projects", project, thread + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, [Word("please build it"), Call("t1"), Result("t1", Output()), Word("thank you"), .. more]);
        return path;
    }

    /// <summary>A record BeagleTerm keeps of a panel.</summary>
    public string Panel(string kind, string key, object header, params string[] lines)
    {
        var fields = JsonSerializer.SerializeToElement(header).EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
        (fields["beagleTranscript"], fields["kind"], fields["key"]) = (1, kind, key);
        var path = Path.Combine(Data, "transcripts", kind, key + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, [JsonSerializer.Serialize(fields), .. lines]);
        return path;
    }

    /// <summary>A record of a chat, whose stream names its thread in two pieces.</summary>
    public string Chat(string thread, string key = "chat")
    {
        var text = $$"""{"type":"system","subtype":"init","session_id":"{{thread}}"}""";
        string[] pieces = [text[..50], text[50..]];
        return Panel("pipes", key, new { cwd = "/elsewhere" }, [.. pieces.Select(p => Convert.ToBase64String(Encoding.UTF8.GetBytes(p)))]);
    }

    // ---- temporary folders ----

    /// <summary>A file in the temporary folder, as <c>name/file</c> or by its name alone. Returns the path of the thing at the top.</summary>
    public string Leave(string name, int bytes = 50_000)
    {
        var path = Path.Combine(Temporary, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        return Path.Combine(Temporary, name.Split('/')[0]);
    }

    // ---- the host ----

    public List<string> Opened { get; } = [];
    public HashSet<ulong> Locked { get; } = [];
    public List<ClaudeProcess> Running { get; } = [];
    public Dictionary<int, ProcessBirth> Processes { get; } = [];
    public int Full { get; set; } = 10;
    /// <summary>Called when the open files are asked for.</summary>
    public Action? Asked { get; set; }

    public OpenFiles Open()
    {
        Asked?.Invoke();
        return new OpenFiles(Opened, Locked, Opened.Select(WhatIs).OfType<FileIdentity>().ToHashSet(), WhatIs);
    }
    public IReadOnlyList<ClaudeProcess> Claudes() => Running;
    public ProcessBirth? Process(int pid) => Processes.GetValueOrDefault(pid);
    public int? FullPercent(string path) => Full;
}
