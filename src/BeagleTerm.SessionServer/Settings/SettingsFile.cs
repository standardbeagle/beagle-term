using System.Text.RegularExpressions;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Settings;

/// <summary>
/// The settings of this host in one file, a line each (<c>max-running "3"</c>), read again while the server runs
/// (docs/design/live-settings.md). A change counts as a whole or not at all: a file that can't be understood or read keeps
/// what counted before, and <see cref="Problem"/> says so. Nothing is ended by a change; what starts afterwards has the new values.
/// </summary>
/// <typeparam name="T">The values, never changed in place.</typeparam>
internal sealed class SettingsFile<T> where T : class, IEquatable<T>
{
    internal const int MaxChars = 64 * 1024;

    private readonly string _path;
    private readonly Func<T> _without;
    private readonly Func<T, string, string?, T> _set;
    private readonly Func<T, T> _brokenAtStart;
    private readonly Action<string> _log;
    private readonly Lock _gate = new();
    private volatile Reading _reading;
    /// <summary>The text the last look found when it is not what counts yet: an editor may be in the middle of writing it.</summary>
    private Text? _seen;

    /// <summary>What the file held. <c>Value</c> null: there is no file. <c>Trouble</c>: it could not be read.</summary>
    private sealed record Text(string? Value, string? Trouble = null);

    /// <param name="Values">Null: no file, so the settings are those without one.</param>
    private sealed record Reading(Text From, T? Values, string? Problem);

    /// <param name="without">The settings a file changes: the variables, then the defaults.</param>
    /// <param name="set">One line of the file put into the settings. A name it does not know changes nothing (a newer build's); a value that can't be is a <see cref="FormatException"/> that says what can.</param>
    /// <param name="brokenAtStart">What counts when the first reading fails, and there is nothing to keep.</param>
    public SettingsFile(string path, Func<T> without, Func<T, string, string?, T> set, Action<string> log, Func<T, T>? brokenAtStart = null)
    {
        _path = path;
        _without = without;
        _set = set;
        _log = log;
        _brokenAtStart = brokenAtStart ?? (s => s);
        var text = Read();
        _reading = Judge(text, null);
        if (_reading.Problem is { } problem) _log(problem);
    }

    /// <summary>The settings that count now.</summary>
    public T Now => _reading.Values ?? _without();

    /// <summary>Why the file as it stands does not count, for the user; null when it does.</summary>
    public string? Problem => _reading.Problem;

    /// <summary><see cref="Now"/> or <see cref="Problem"/> is another. Told in order, one at a time; it must not call back here.</summary>
    public Action? Changed { get; set; }

    /// <summary>Looks whether the file was changed by somebody else. It counts once two looks found the same text.</summary>
    public void Look()
    {
        lock (_gate)
        {
            var text = Read();
            if (text == _reading.From) { _seen = null; return; }
            if (text != _seen) { _seen = text; return; }
            Take(text);
        }
    }

    /// <summary>Writes one setting into the file, which keeps everything else in it, and takes it at once. Null, or why not.</summary>
    public string? Write(string name, string value) => Write([(name, value)], null);

    /// <summary>
    /// Writes these settings, and every line of a name that is there several times anew, in one go: a null leaves it as it is. It starts
    /// from what the file holds now, also when no look has found that yet. Null, or why not.
    /// </summary>
    public string? Write(IReadOnlyList<(string Name, string Value)> settings, (string Name, IReadOnlyList<string> Values)? list) => Write(text =>
    {
        foreach (var (name, value) in settings) text = With(text, name, value);
        return list is var (repeated, values) ? WithAll(text, repeated, values) : text;
    });

    private string? Write(Func<string, string> change)
    {
        lock (_gate)
        {
            var text = Read();
            var before = Judge(text, _reading);
            // Not over a mistake in it: what else the user meant there is not known.
            if (before.Problem is { } broken) return broken;
            string next;
            try { next = change(text.Value ?? ""); }
            catch (FormatException ex) { return ex.Message; }
            if (next.Length > MaxChars) return $"{Path.GetFileName(_path)} would be longer than {MaxChars / 1024} KB";
            // Through a link: the user may keep the file elsewhere.
            var tmp = "";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var file = new FileInfo(_path);
                var target = file.LinkTarget is null ? _path : file.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
                tmp = $"{target}.{Environment.ProcessId}.tmp";
                using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(System.Text.Encoding.UTF8.GetBytes(next));
                    stream.Flush(flushToDisk: true);
                }
                SharedFile.Replace(tmp, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { if (tmp.Length > 0) File.Delete(tmp); } catch (Exception) { /* nothing more to do */ }
                _log($"{Path.GetFileName(_path)} could not be written ({ex.GetType().Name})");
                return $"{Path.GetFileName(_path)} can't be written: {ChatQueueService.ProblemOf(ex)}";
            }
            Take(new Text(next));
            return null;
        }
    }

    // Under _gate.
    private void Take(Text text)
    {
        _seen = null;
        var was = _reading;
        var before = Now;
        _reading = Judge(text, was);
        var problem = _reading.Problem;
        if (problem != was.Problem) _log(problem ?? $"{Path.GetFileName(_path)} counts again");
        else if (!Now.Equals(before)) _log($"{Path.GetFileName(_path)} was changed: {Now}");
        if (problem != was.Problem || !Now.Equals(before)) Changed?.Invoke();
    }

    private Reading Judge(Text text, Reading? before)
    {
        if (text == new Text(null)) return new(text, null, null);
        var why = text.Trouble;
        if (why is null)
            try { return new(text, Parse(text.Value!), null); }
            catch (FormatException ex) { why = ex.Message; }
        return new(text, before is null ? _brokenAtStart(_without()) : before.Values,
            $"{Path.GetFileName(_path)} can't be used, and {(before is null ? "the defaults count" : "what it said before still counts")}: {why}");
    }

    private Text Read()
    {
        try
        {
            using var stream = SharedFile.OpenRead(_path);
            using var reader = new StreamReader(stream);
            var chars = new char[MaxChars + 1];
            var read = reader.ReadBlock(chars, 0, chars.Length);
            return read > MaxChars ? new(null, $"it is longer than {MaxChars / 1024} KB") : new(new string(chars, 0, read));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(null, ex.GetType().Name); }
    }

    private T Parse(string text)
    {
        var settings = _without();
        var reader = new KdlReader(text);
        while (reader.TryReadNode(out var name, out var value))
        {
            settings = _set(settings, name, value);
            reader.ReadMoreArguments([]);
            reader.SkipBlock();
        }
        return reader.IsAtEnd() ? settings : throw new FormatException("every line is a setting such as  name \"value\"");
    }

    /// <summary>The text with these lines of a name, as the last ones, in place of all it has.</summary>
    private string WithAll(string text, string name, IReadOnlyList<string> values)
    {
        var line = new Regex($"^[ \\t]*{Regex.Escape(name)}[ \\t]+\"(?:[^\"\\\\\r\n]|\\\\[^\r\n])*\"[ \\t]*(?:\r?\n|\\z)", RegexOptions.Multiline, TimeSpan.FromSeconds(1));
        var there = 0;
        var reader = new KdlReader(text);
        while (reader.TryReadNode(out var node, out _))
        {
            if (node == name) there++;
            reader.ReadMoreArguments([]);
            reader.SkipBlock();
        }
        // One with a remark behind it, or a line that is none because it is within a comment or a block: what the user wrote is not thrown away.
        if (line.Count(text) != there || text.Contains("/*", StringComparison.Ordinal))
            throw new FormatException($"{Path.GetFileName(_path)} has remarks beside these lines that would be lost: edit the file itself");
        text = line.Replace(text, "");
        if (text.Length > 0 && !text.EndsWith('\n')) text += "\n";
        text += string.Concat(values.Select(v => $"{name} \"{ProcessUtils.EscapeKdl(v)}\"\n"));
        Parse(text);
        return text;
    }

    /// <summary>The text with one setting in it, in its place or as a last line. The last line of a name is the one that counts.</summary>
    private string With(string text, string name, string value)
    {
        var line = $"{name} \"{ProcessUtils.EscapeKdl(value)}\"";
        var wanted = _set(Parse(text), name, value);
        var there = Regex.Matches(text, $"^[ \\t]*{Regex.Escape(name)}[ \\t]+\"[^\"\\r\\n]*\"", RegexOptions.Multiline, TimeSpan.FromSeconds(1));
        if (there.Count > 0)
        {
            var last = there[^1];
            var changed = text[..last.Index] + line + text[(last.Index + last.Length)..];
            // Not when that line was within a comment or a block, where it means nothing.
            try { if (Parse(changed).Equals(wanted)) return changed; }
            catch (FormatException) { }
        }
        return text + (text.Length == 0 || text.EndsWith('\n') ? "" : "\n") + line + "\n";
    }
}
