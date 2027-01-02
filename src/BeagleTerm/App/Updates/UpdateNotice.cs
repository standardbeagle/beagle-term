using System.Globalization;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Updates;

/// <summary>
/// The window's side of a deploy push that is about to close it (scripts/push-windows-apply.ps1,
/// tests/Statewalk/models/deploy-update-notice.kdl). The push writes a notice and keeps it fresh; this class shows
/// it to the page, and writes back that it was seen and what the user chose. The push alone decides when it goes on: it
/// writes that time into the notice.
/// <para>
/// Files, because the push runs in another Windows session, where no window message and no <c>Local\</c> object of this one
/// reaches, and because the answer carries more than an event can. Both sides write in place and read with shared access:
/// half a file does not parse and is read again at the next look.
/// </para>
/// </summary>
internal sealed class UpdateNotice : IDisposable
{
    public const string NoticeFileName = "update-notice.json";
    public const string AnswerFileName = "update-answer.json";

    internal static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(1);

    /// <summary>The push writes the notice every 5 seconds. One this old has no push behind it: that was killed before it cleaned up.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(20);

    private const int MaxFileBytes = 4096;
    private static readonly string[] Choices = ["now", "delay", "wait"];

    /// <param name="GoesAt">When the push goes on, unless the user chooses otherwise.</param>
    /// <param name="LimitAt">When it goes on whatever the user chose.</param>
    /// <param name="Choice">The last choice the push has taken up: <c>now</c>, <c>delay</c>, <c>wait</c> or null.</param>
    internal sealed record Pending(string Id, DateTimeOffset GoesAt, DateTimeOffset LimitAt, string? Choice);

    private readonly string _noticePath;
    private readonly string _answerPath;
    private readonly TimeProvider _time;
    private readonly Action<string> _log;
    private readonly Lock _gate = new();
    private ITimer? _timer;
    private Pending? _pending;
    private DateTimeOffset _writtenAt;
    private string? _acknowledged;

    public UpdateNotice(string directory, TimeProvider? time = null, Action<string>? log = null)
    {
        _noticePath = Path.Combine(directory, NoticeFileName);
        _answerPath = Path.Combine(directory, AnswerFileName);
        _time = time ?? TimeProvider.System;
        _log = log ?? (_ => { });
    }

    /// <summary>
    /// The notice as it is now (null: none), and whether the user's last choice could not be written. Raised in order, when
    /// either changes and whenever a page asks.
    /// </summary>
    public event Action<Pending?, bool>? Changed;

    /// <summary>
    /// A page is there and can show a warning. Looking starts with the first one and not before: a notice is acknowledged only
    /// where somebody can see it, and a router without a page (a test's) never reads the user's own folder.
    /// </summary>
    public void PageAsks()
    {
        lock (_gate)
        {
            _timer ??= _time.CreateTimer(CallbackGuard.ForTimer("update notice", _log, Look, _time), null, LookEvery, LookEvery);
            if (!LookLocked()) Changed?.Invoke(_pending, false);
        }
    }

    /// <summary>
    /// The user's choice for the notice <paramref name="id"/>. One for a notice that is gone or was replaced is dropped, and
    /// the page is told what is there now.
    /// </summary>
    public void Answer(string? id, string? choice)
    {
        lock (_gate)
        {
            if (_pending is null || _pending.Id != id || !Choices.Contains(choice))
            {
                Changed?.Invoke(_pending, false);
                return;
            }
            // `press` is new every time: a second "15 minutes" is a choice of its own.
            if (!Write(new { id, choice, press = Guid.NewGuid().ToString("N") })) Changed?.Invoke(_pending, true);
        }
    }

    internal void Look()
    {
        lock (_gate) LookLocked();
    }

    /// <summary>True when it raised <see cref="Changed"/>.</summary>
    private bool LookLocked()
    {
        var next = Read();
        if ((_time.GetUtcNow() - _writtenAt).Duration() > StaleAfter) next = null;
        if (next is not null && next.Id != _acknowledged && Write(new { id = next.Id })) _acknowledged = next.Id;
        if (next == _pending) return false;
        if (next?.Id != _pending?.Id) _log(next is null ? "the deploy's notice is gone" : $"a deploy is about to close this window at {next.GoesAt:O}");
        _pending = next;
        Changed?.Invoke(next, false);
        return true;
    }

    /// <summary>The notice in the file, null when there is none. One that cannot be read now leaves what was known, until that is stale.</summary>
    private Pending? Read()
    {
        try
        {
            if (!File.Exists(_noticePath)) return null;
            using var file = new FileStream(_noticePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > MaxFileBytes) return _pending;
            using var json = JsonDocument.Parse(file);
            var root = json.RootElement;
            var id = root.GetProperty("id").GetString();
            if (string.IsNullOrEmpty(id)) return _pending;
            var read = new Pending(id, Time(root, "goesAt"), Time(root, "limitAt"),
                root.TryGetProperty("choice", out var c) && c.GetString() is { } choice && Choices.Contains(choice) ? choice : null);
            _writtenAt = Time(root, "writtenAt");
            return read;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException
            or InvalidOperationException or FormatException)
        {
            return _pending;
        }
    }

    private static DateTimeOffset Time(JsonElement root, string name) =>
        DateTimeOffset.Parse(root.GetProperty(name).GetString() ?? "", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private bool Write(object answer)
    {
        try
        {
            using var file = new FileStream(_answerPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            JsonSerializer.Serialize(file, answer);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"could not answer the deploy: {ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }
}
