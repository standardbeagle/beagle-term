namespace BeagleTerm.Utilities;

/// <summary>
/// The PTY host's log. A host runs for as long as a terminal it holds, through any number of app updates, so it bounds
/// its log itself while it runs: size, number and age as in <see cref="LogFiles"/>, checked at the start, every
/// <see cref="LogFiles.AgeCheckEvery"/>, and when the file has reached its size.
/// <para>
/// The file is opened per line and never held. A host of an older build writes the same way, by name: when the session
/// server moves the file away (it asks <see cref="LogFiles.KeepWithinLimits"/> too), that host's next line starts a new
/// one. Never throws: a log must not end the terminals.
/// </para>
/// </summary>
internal sealed class BoundedLineLog : IDisposable
{
    /// <summary>While the file cannot be moved it grows to this, and then lines are dropped until it can.</summary>
    internal const long HardCapBytes = 4 * LogFiles.MaxBytes;

    internal static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(60);

    private readonly string? _path;
    private readonly string _writer;
    private readonly int _files;
    private readonly int _days;
    private readonly TimeProvider _clock;
    private readonly object _lock = new();
    private readonly ITimer? _check;
    private DateTime _retryAt;

    /// <summary><paramref name="writer"/> begins each line, after the time; a null <paramref name="path"/> logs nothing.</summary>
    public BoundedLineLog(string? path, string writer, int files, int days, TimeProvider? clock = null)
    {
        _path = path;
        _writer = writer;
        _files = files;
        _days = days;
        _clock = clock ?? TimeProvider.System;
        if (path is null) return;
        try { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the writes fail the same way */ }
        Check();
        // Said in the log itself: the writer is the only log this process has.
        _check = _clock.CreateTimer(CallbackGuard.ForTimer("log size check", Write, Check, _clock), null, LogFiles.AgeCheckEvery, LogFiles.AgeCheckEvery);
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public void Write(string line)
    {
        if (_path is null) return;
        lock (_lock)
        {
            if (Append(line) >= LogFiles.MaxBytes && Now >= _retryAt) Check();
        }
    }

    private void Check()
    {
        lock (_lock)
        {
            try
            {
                if (LogFiles.KeepWithinLimits(_path!, _files, _days, Now) is { } said) Append($"log: {said}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _retryAt = Now + RetryAfter;
                Append($"log: the check for old files could not finish ({ex.GetType().Name}); trying again later");
            }
        }
    }

    /// <summary>Adds a line, and returns the size of the file with it (0 when it could not be written).</summary>
    private long Append(string line)
    {
        try
        {
            // Delete is shared so that whoever moves the file meanwhile, does; the line then ends the moved file.
            using var stream = new FileStream(_path!, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
            if (stream.Length < HardCapBytes)
                stream.Write(System.Text.Encoding.UTF8.GetBytes($"{Now:O} [{_writer}] {line}{Environment.NewLine}"));
            return stream.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    public void Dispose() => _check?.Dispose();
}

/// <summary>
/// How much of one program's error output goes into the log. It can be anything, and as much as the program likes: past
/// these bounds it would push out the host's own lines. The rest is counted, and the count is written down.
/// </summary>
internal sealed class ErrorOutputAllowance
{
    internal const int LineChars = 1000;
    internal const int CharsPerDay = 256 * 1024;

    /// <summary>What the log puts before each line, about: counted, or a flood of empty lines would cost nothing.</summary>
    internal const int LineOverhead = 100;

    private DateTime _day;
    private int _used;
    private long _left;

    /// <summary>What to log for <paramref name="line"/>, or null when today's allowance is used up.</summary>
    public string? Take(string line, DateTime now)
    {
        var said = "";
        if (now.Date != _day)
        {
            said = LeftOut();
            _day = now.Date;
            _used = 0;
            _left = 0;
        }
        if (_used >= CharsPerDay)
        {
            _left++;
            return null;
        }
        var text = line.Length <= LineChars ? line : $"{line[..LineChars]} [{line.Length - LineChars} more characters]";
        _used += text.Length + LineOverhead;
        if (_used >= CharsPerDay) text += " [this program's error output is not logged any more today]";
        return said.Length == 0 ? text : $"[{said}] {text}";
    }

    /// <summary>How many lines were left out since the last one logged, in words; "" for none.</summary>
    public string LeftOut() => _left == 0 ? "" : $"{_left} lines of its error output were not logged";
}
