using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/file-upload.kdl against the daemon's paste.file* methods, on a real folder.
///
/// Bindings:
///   begin, first, rest, end, giveUp   paste.fileBegin, fileAppend, fileEnd, fileAbort
///   firstCutOff                       the slice on a connection that has gone; the bytes such a write can leave behind are put there
///   firstAgain / endTooEarly          the same requests at the wrong time: the refusal's code is held to the one named here
///   diskFills                         the next slice, with a disk that says it has only its reserve left
///   replaced                          another handler over the same folder
///   clearAway, clearAwayBesideAFile   two days on, a small file is attached and given up
/// Observed: paste.fileStatus for the upload, and the folder itself for the file.
/// </summary>
sealed class FileUploadDriver : IScenarioDriver
{
    public const string Fixture = "one-file-in-slices";
    private const string Name = "report.pdf";
    private const int Slice = 5;
    private static readonly byte[] Source = "first, then the rest"u8.ToArray();

    private readonly string _images;
    private readonly string _files;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly Peer _window = new();
    private PasteRpcHandler _daemon;
    private long _free = long.MaxValue / 4;
    private string? _upload;
    private string? _path;

    public FileUploadDriver(string directory)
    {
        _images = Path.Combine(Directory.CreateDirectory(directory).FullName, "pasted-images");
        _files = Path.Combine(directory, "pasted-files");
        _daemon = Start();
    }

    public void Dispose() { }

    private PasteRpcHandler Start() => new(_images, _time, room: folder => new DiskRoom(folder, () => _free));

    private Task<JsonElement> CallAsync(string method, JsonObject args, CancellationToken ct = default)
        => Rpc.CallAsync(_daemon, _window, method, args, ct);

    private Task<JsonElement> AppendAsync(int from, int to, CancellationToken ct = default) => CallAsync(PasteFileMethods.Append,
        new JsonObject { ["uploadId"] = _upload, ["offset"] = from, ["data"] = Convert.ToBase64String(Source, from, to - from) }, ct);

    private Task<JsonElement> EndAsync() => CallAsync(PasteFileMethods.End, new JsonObject { ["uploadId"] = _upload });

    private async Task<string> BeginAsync(string name, int size)
        => (await CallAsync(PasteFileMethods.Begin, new JsonObject { ["name"] = name, ["size"] = size })).GetProperty("result").GetProperty("uploadId").GetString()!;

    private static string? Code(JsonElement frame) => frame.TryGetProperty("error", out var e)
        ? e.TryGetProperty("data", out var d) && d.TryGetProperty("code", out var c) ? c.GetString() : "error"
        : null;

    /// <summary>Done when the daemon answered as it should: with <paramref name="code"/>, or null for a yes.</summary>
    private static Reply Expect(JsonElement frame, string? code = null)
        => Code(frame) == code ? Reply.Done() : Reply.Fault($"expected {code ?? "a result"}, got {frame}");

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "begin":
                _upload = await BeginAsync(Name, Source.Length);
                _path = null;
                return Reply.Done();
            case "first": return Expect(await AppendAsync(0, Slice));
            case "firstCutOff":
                try
                {
                    await AppendAsync(0, Slice, new CancellationToken(canceled: true));
                    return Reply.Fault("a connection that had gone was answered");
                }
                catch (OperationCanceledException) { }
                await File.WriteAllBytesAsync(Parts().Single(), "torn"u8.ToArray());
                return Reply.Done();
            case "firstAgain": return Expect(await AppendAsync(0, Slice), "out-of-step");
            case "endTooEarly": return Expect(await EndAsync(), "incomplete");
            case "rest": return Expect(await AppendAsync(Slice, Source.Length));
            case "end":
            case "endAgain":
            {
                var frame = await EndAsync();
                if (Code(frame) is not null) return Expect(frame);
                var path = frame.GetProperty("result").GetProperty("path").GetString();
                if (_path is not null && path != _path) return Reply.Fault($"the end asked again answered {path}, not {_path}");
                _path = path;
                return Reply.Done();
            }
            case "giveUp":
                _path = null;
                return Expect(await CallAsync(PasteFileMethods.Abort, new JsonObject { ["uploadId"] = _upload }));
            case "diskFills":
            {
                var from = await ReceivedAsync() ?? 0;
                var free = _free;
                _free = DiskRoom.Reserve;
                var frame = await AppendAsync((int)from, (int)from + 1);
                _free = free;
                return Expect(frame, "disk-full");
            }
            case "replaced":
                _daemon = Start();
                return Reply.Done();
            case "clearAway":
            case "clearAwayBesideAFile":
                _time.Advance(TimeSpan.FromDays(2));
                return Expect(await CallAsync(PasteFileMethods.Abort, new JsonObject { ["uploadId"] = await BeginAsync("other.txt", 1) }));
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<long?> ReceivedAsync()
    {
        var frame = await CallAsync(PasteFileMethods.Status, new JsonObject { ["uploadId"] = _upload });
        return Code(frame) is null ? frame.GetProperty("result").GetProperty("received").GetInt64() : null;
    }

    private string[] Everything() => Directory.Exists(_files) ? Directory.GetFiles(_files, "*", SearchOption.AllDirectories) : [];
    private IEnumerable<string> Parts() => Everything().Where(f => Path.GetFileName(f).StartsWith('.'));

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var received = _upload is null ? null : await ReceivedAsync();
        var files = Everything();
        if (machine == "Upload")
        {
            return Reply.Ok(received switch
            {
                null => files.Length == 0 ? "None" : "Forgotten",
                0 => "Begun",
                Slice => "Half",
                _ when received == Source.Length => _path is null ? "All" : "Saved",
                _ => $"Other({received} bytes)",
            });
        }
        var named = files.Except(Parts()).ToArray();
        if (named.Length > 1) return Reply.Ok("Two");
        if (named.Length == 1)
        {
            if (Path.GetFileName(named[0]) != Name || Parts().Any()) return Reply.Ok($"Other({string.Join(", ", files.Select(Path.GetFileName))})");
            return Reply.Ok((await File.ReadAllBytesAsync(named[0])).AsSpan().SequenceEqual(Source) ? "Whole" : "Short");
        }
        if (files.Length == 0) return Reply.Ok(_path is null ? "Absent" : "Swept");
        var part = await File.ReadAllBytesAsync(Parts().Single());
        var counted = (int)(received ?? 0);
        return Reply.Ok(part.Length >= counted && part.AsSpan(0, counted).SequenceEqual(Source.AsSpan(0, counted)) ? "Part" : "Mixed");
    }
}
