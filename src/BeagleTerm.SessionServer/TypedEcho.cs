using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer;

/// <summary>Where a program shows what is typed into it, as its screen has it now: an agent's input box, or the shell's command line.</summary>
/// <param name="Text">Its text. Empty for an agent's box that shows only its hint.</param>
/// <param name="Row">Where the next letter goes, from the top of the visible screen.</param>
/// <param name="Left">Where a line that is full goes on in the next row.</param>
/// <param name="Before">What its row shows up to there: how a window finds the place again on a screen that has moved.</param>
/// <param name="Inside">The next letter goes into the text and not behind it.</param>
internal readonly record struct TypingField(string Text, int Row, int Col, int Left, int Cols, int Rows, string Before, bool Box, bool Inside)
{
    /// <summary>
    /// The message box of an agent whose box is known (<see cref="ActivityClassifier.IsMessageSign"/>), and nothing in or around it
    /// speaks of a secret. Only there may a window show letters the agent has not.
    /// </summary>
    public bool Message { get; init; }

    /// <summary>Spaces between the last letter and the place of the next one.</summary>
    public int Blanks { get; init; }
}

/// <summary>
/// What became of the numbered keys the terminal has (<see cref="TypedKeys"/>): which of them the program has shown, or has read
/// without showing. Having a key is not having shown it: a program on a host short of CPU reads and redraws late, and until
/// then the user sees nothing of it.
/// <para>
/// A key counts as shown when the program's own input field holds the text as it is after that key. Spaces and line breaks are
/// left out of the comparison, since the program wraps the text as it likes. So a window that draws the letters not yet shown
/// behind the field never shows one twice, whatever the program redraws. Only the spaces at the end of a shell's line count, which draws
/// them as typed: its next letter goes behind them. A key the field can't prove counts once the
/// program has read everything and has drawn since, or has had time to.
/// </para>
/// Pure: the clock, the field and the count of unread bytes are handed in. The text of the keys is kept only until they are shown.
/// </summary>
internal sealed class TypedEcho
{
    /// <summary>The program read all of it and drew something else: its answer to the last key may still come for this long.</summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(200);
    /// <summary>
    /// The same for a program that reads this soon after a key was typed. Below the 250 ms after which a window says that keys are
    /// late, so a key that an unhurried program ignores says nothing.
    /// </summary>
    internal static readonly TimeSpan SettlePrompt = TimeSpan.FromMilliseconds(90), Prompt = TimeSpan.FromMilliseconds(150);
    /// <summary>The program read all of it and drew nothing: it has no answer to that key.</summary>
    internal static readonly TimeSpan Ignored = TimeSpan.FromSeconds(1), IgnoredInField = TimeSpan.FromSeconds(3);
    /// <summary>The same where nobody can say what was read (Windows, macOS), and the program draws nothing at all.</summary>
    internal static readonly TimeSpan NobodyKnows = TimeSpan.FromSeconds(30);
    /// <summary>Characters followed. Behind them, keys are only counted.</summary>
    internal const int MostText = 16 * 1024;

    private sealed class Key(long seq, DateTime typedAt)
    {
        public long Seq => seq;
        public DateTime TypedAt => typedAt;
        /// <summary>The field's text after it, without spaces; null when that can't be told.</summary>
        public string? After;
        /// <summary>The spaces at its end.</summary>
        public int Blanks;
        /// <summary>It does something other than writing: an Enter, an arrow.</summary>
        public bool Acts;
        /// <summary>Backspace in an empty field.</summary>
        public bool ChangesNothing;
        /// <summary>The program had read it, and had drawn after that.</summary>
        public DateTime? ReadAt, DrewAt;
    }

    private readonly List<Key> _keys = [];
    private string? _typist;
    private long _run, _last;
    /// <summary>The field's text after the keys typed so far; null when that can't be told.</summary>
    private string? _expected;
    private bool _pasting, _acted;
    /// <summary>The keys that wait were typed into an agent's box, and since when that box has not been on the screen.</summary>
    private bool _intoBox;
    private DateTime? _goneAt;
    /// <summary>The field as the shown keys left it.</summary>
    private string _shown = "";
    private int _shownBlanks;

    /// <summary>Keys the program has not shown.</summary>
    public bool Pending => _keys.Count > 0;

    /// <summary>One of them does something other than writing. Until its program has answered it, what is typed next may go to another, a password prompt too.</summary>
    public bool ActsPending => _keys.Exists(k => k.Acts);

    /// <summary>The field holds what it should, so the letters behind <see cref="Shown"/> can be drawn after it.</summary>
    public bool Follows { get; private set; }

    /// <summary>This program's box has shown a letter that was typed: it is not one that hides them.</summary>
    public bool BoxEchoes { get; private set; }

    /// <summary>The sign in front of the box when it was last empty, and in front of the one that showed a letter.</summary>
    private string? _sign, _echoedBehind;

    /// <summary>The box held text that was not followed as it was typed, and that text speaks of a secret: a label, perhaps.</summary>
    private bool _foreign;

    /// <summary>
    /// This box is the one that has shown a letter: the same program may put another in its place, one that hides them. An empty
    /// one is told by its sign, and one with text by holding what the last key left in it.
    /// </summary>
    public bool Echoes(TypingField field) => BoxEchoes && !_foreign && (field.Text.Length > 0 ? Bare(field.Text) == _shown : _echoedBehind == InFront(field));

    /// <summary>The box showed something other than the letter it was given, a sign for each perhaps, and no letter since.</summary>
    public bool BoxDiffers { get; private set; }

    private static string InFront(TypingField field) => field.Before[..Math.Min(field.Left, field.Before.Length)].TrimEnd();

    /// <summary>The shell read a letter and its line did not show it (<c>stty -echo</c> at the prompt) or showed something else, and none has shown since.</summary>
    public bool LineHides { get; private set; }

    /// <summary>Whose keys these are, their run, and the last one shown.</summary>
    public (string Typist, long Run, long Through)? Shown =>
        _typist is null ? null : (_typist, _run, _keys.Count > 0 ? _keys[0].Seq - 1 : _last);

    /// <summary>The terminal has the key. <paramref name="field"/>: as it stood before.</summary>
    public void Typed(TypedName name, ReadOnlySpan<byte> bytes, TypingField? field, DateTime now)
    {
        if (_typist != name.Typist || _run != name.Run) _keys.Clear();
        (_typist, _run, _last) = (name.Typist, name.Run, name.Seq);
        if (_keys.Count == 0)
        {
            if (field is { Box: true } box && !Echoes(box)) (BoxEchoes, _foreign) = (false, ActivityClassifier.MentionsSecret(box.Text));
            _expected = field is { Box: false } line ? line.Text.TrimEnd() + new string(' ', line.Blanks) : field?.Text;
            _shownBlanks = field is { Box: false } shell ? shell.Blanks : 0;
            _shown = Bare(_expected);
            _pasting = false;
            Follows = field is { Inside: false };
            (_intoBox, _goneAt) = (field is { Box: true }, null);
            if (field is { Box: true, Text: "" } empty) _sign = InFront(empty);
        }
        _acted = false;
        var before = _expected;
        _expected = After(_expected, Encoding.UTF8.GetString(bytes), field?.Box ?? false);
        if (_expected?.Length > MostText) _expected = null;
        _keys.Add(new(name.Seq, now)
        {
            After = _expected is null ? null : Bare(_expected), Blanks = _expected is null ? 0 : _expected.Length - _expected.TrimEnd().Length, Acts = _acted,
            ChangesNothing = !_acted && before is "" && _expected is "" && bytes.IndexOfAnyExcept((byte)0x7f, (byte)'\b') < 0,
        });
    }

    /// <summary>The last key was refused.</summary>
    public void NotWritten(TypedName name)
    {
        if (_typist != name.Typist || _run != name.Run || _last != name.Seq) return;
        _keys.RemoveAll(k => k.Seq == name.Seq);
        _last = name.Seq - 1;
        _expected = null;
    }

    /// <summary>It will not be written, and its number is spent: the program is stopped and gets no signal keys.</summary>
    public void Spent(TypedName name)
    {
        NotWritten(name);
        if (_typist == name.Typist && _run == name.Run && _last == name.Seq - 1) _last = name.Seq;
    }

    /// <summary>Something else was typed here, by a program or another window: what the field should hold is not known.</summary>
    public void TypedByAnother()
    {
        if (_keys.Count == 0) return;
        // Nor can the next draw show that the box puts a sign in place of a letter.
        (BoxEchoes, BoxDiffers) = (false, true);
        _expected = null;
        foreach (var k in _keys) k.After = null;
        Follows = false;
    }

    /// <summary>
    /// Looks at the terminal. <paramref name="unread"/>: bytes the program has not read, null when nobody can say.
    /// <paramref name="echoed"/>: the terminal itself shows what is typed, or hides it on purpose, so there is nothing to wait for.
    /// <paramref name="drew"/>: output has arrived since the last look.
    /// </summary>
    public void Look(TypingField? field, int? unread, bool echoed, bool drew, DateTime now)
    {
        var text = field is { } f ? Bare(f.Text) : null;
        if (_keys.Count == 0)
        {
            Follows = field is { Inside: false };
            return;
        }
        if (!echoed && BoxMayComeBack(field, unread, now))
        {
            Follows = false;
            return;
        }
        if (echoed || (field is null && unread is null or 0))
        {
            AllShown(text, field);
            return;
        }
        if (field is null)
        {
            Follows = false;
            return;
        }

        if (text != _shown && _keys.FindIndex(k => k.After == text) is >= 0 and var at)
        {
            // A sign that stands for every letter is no letter, and a password may contain that very sign.
            if (text!.Length > _shown.Length && text.AsSpan(_shown.Length).ToString().Any(char.IsLetterOrDigit))
            {
                if (field.Value.Box) (BoxEchoes, BoxDiffers, _echoedBehind) = (true, false, _sign);
                else LineHides = false;
            }
            // Only signs, as typed: this may as well be a box that shows one for each letter.
            else if (field.Value.Box && text.Length > _shown.Length && text.AsSpan(_shown.Length).IndexOfAnyExcept("*#•●○◦·▪■") < 0) BoxEchoes = false;
            _shownBlanks = _keys[at].Blanks;
            _keys.RemoveRange(0, at + 1);
            _shown = text!;
            // The rest is waited for anew: this may have been the first of several draws.
            foreach (var k in _keys) (k.ReadAt, k.DrewAt) = (null, null);
            drew = false;
        }
        while (!field.Value.Box && text == _shown && _keys.Count > 0 && _keys[0] is var space && space.After == text
               && space.Blanks > _shownBlanks && space.Blanks <= field.Value.Blanks)
        {
            _shownBlanks = space.Blanks;
            _keys.RemoveAt(0);
            drew = false;
        }
        // It has read one input in part, as it may with a long one: the inputs before that are shown, and this one is under way.
        var partly = text == _shown ? -1 : PartlyShown(text!);
        if (partly > 0)
        {
            (_shown, _shownBlanks) = (_keys[partly - 1].After!, _keys[partly - 1].Blanks);
            _keys.RemoveRange(0, partly);
        }
        Follows = text == _shown && !field.Value.Inside && !BehindASpaceNotCounted(field.Value);
        if (_keys.Count == 0) return;

        if (unread == 0) foreach (var k in _keys) k.ReadAt ??= now;
        // Something is unread, so the last one is, whatever was seen between its number and its write.
        else if (unread > 0) (_keys[^1].ReadAt, _keys[^1].DrewAt) = (null, null);
        if (drew) foreach (var k in _keys) if (unread is null || k.ReadAt is not null) k.DrewAt ??= now;

        var done = -1;
        for (var i = _keys.Count - 1; i >= 0 && done < 0; i--)
            if (!_keys[i].ChangesNothing && Done(_keys[i], Behind(i, text!, partly >= 0), unread is null, now)) done = i;
        if (done >= 0)
        {
            var behind = Behind(done, text!, partly >= 0);
            var left = _keys[done];
            // It never showed what it was given. An Enter among it may have started anything; letters need a new proof.
            // The same where a sign stands for the letter. (Behind a cursor that is inside the text, a shell suggests the rest.)
            var other = left.After is { } after && after != text;
            LineHides |= !field.Value.Box && (behind || (other && !field.Value.Inside));
            if (other || (behind && _keys.Take(done + 1).Any(k => k.Acts))) BoxEchoes = false;
            BoxDiffers |= other && field.Value.Box;
            // An arrow, a Tab or an Escape put another text there: a recalled line, or a label of a box for something else.
            if (left.After is null && field.Value.Box && text != _shown) (BoxEchoes, BoxDiffers) = (false, true);
            _keys.RemoveRange(0, done + 1);
            (_shown, _shownBlanks) = (text!, field.Value.Box ? left.Blanks : field.Value.Blanks);
            if (left.After != text)
            {
                _expected = null;
                foreach (var k in _keys) k.After = null;
                Follows = false;
            }
        }
        while (_keys.Count > 0 && _keys[0].ChangesNothing && (unread is null || _keys[0].ReadAt is not null)) _keys.RemoveAt(0);
        if (_keys.Count == 0) AllShown(text, field);
    }

    /// <summary>
    /// The box the keys were typed into is not on the screen. A program clears the screen and draws it again, and that output may
    /// come in two parts: between them there is no box, and that says nothing about the keys. If it stays away, something
    /// else has taken its place. A program that read late may well draw late too, and is given longer. An Enter or an Escape often
    /// does put something else there: an unhurried program's answer to one is not waited for until a window calls it late.
    /// </summary>
    private bool BoxMayComeBack(TypingField? field, int? unread, DateTime now)
    {
        if (!_intoBox || field is { Box: true })
        {
            _goneAt = null;
            return false;
        }
        if (unread == 0) foreach (var k in _keys) k.ReadAt ??= now;
        else if (unread > 0) (_keys[^1].ReadAt, _keys[^1].DrewAt) = (null, null);
        var gone = _goneAt ??= now;
        var late = _keys[^1].ReadAt is { } read && read - _keys[^1].TypedAt > Prompt;
        if (now - gone < (late ? Ignored : ActsPending ? SettlePrompt : Settle)) return true;
        // Its box went away: it has drawn.
        foreach (var k in _keys) if (unread is null || k.ReadAt is not null) k.DrewAt ??= gone;
        return false;
    }

    /// <summary>
    /// The next key is a space, and the place of the next letter may be behind it already: a box is redrawn with more than was looked
    /// at, and on a new row nothing tells. Whoever draws the keys behind the last one shown from there would leave one blank too many.
    /// </summary>
    private bool BehindASpaceNotCounted(TypingField field) =>
        _keys.Count > 0 && _keys[0] is var next && next.After == _shown && next.Blanks > _shownBlanks
        && (field.Blanks > _shownBlanks || field.Before.Length == 0);

    /// <summary>
    /// The field stands as it stood, or in the middle of an input, and what was typed up to this key should have changed it.
    /// Only what the last of them leaves counts: a line typed and submitted leaves the box as empty as it was.
    /// </summary>
    private bool Behind(int key, string text, bool partly)
    {
        if (partly) return true;
        if (text != _shown) return false;
        while (key >= 0 && _keys[key].After is null) key--;
        return key >= 0 && _keys[key].After != text;
    }

    /// <summary>The field can't prove the key, and there is nothing more to wait for.</summary>
    private static bool Done(Key key, bool behind, bool nobodyKnows, DateTime now)
    {
        if (nobodyKnows) return now - key.TypedAt >= NobodyKnows || (key.DrewAt is { } d && (!behind || now - d >= IgnoredInField));
        if (key.ReadAt is not { } read) return false;
        // A program that read it at once is not short of CPU, and answers at once if at all.
        var prompt = read - key.TypedAt <= Prompt;
        return behind
            ? (key.DrewAt is { } drew && now - drew >= (prompt ? SettlePrompt : Settle)) || now - read >= IgnoredInField
            : key.DrewAt is not null || now - read >= (prompt ? SettlePrompt : Ignored);
    }

    /// <summary>The input whose letters the field ends in the middle of; -1 for none.</summary>
    private int PartlyShown(string text)
    {
        var before = _shown;
        for (var i = 0; i < _keys.Count; i++)
        {
            if (_keys[i].After is not { } after) return -1;
            if (text.StartsWith(before, StringComparison.Ordinal) && after.StartsWith(text, StringComparison.Ordinal)) return i;
            before = after;
        }
        return -1;
    }

    /// <summary>Another program is in front, or this one has asked for a secret: nothing is known of its box yet.</summary>
    public void BoxUnknown() => BoxEchoes = BoxDiffers = false;

    private void AllShown(string? text, TypingField? field)
    {
        _keys.Clear();
        _expected = null;
        // Another text than the one last proven: a label, perhaps.
        if (field is { Box: true } && text is not (null or "") && text != _shown) BoxEchoes = false;
        _shown = text ?? "";
        Follows = field is { Inside: false };
    }

    private static string Bare(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var bare = new StringBuilder(text.Length);
        foreach (var c in text) if (!char.IsWhiteSpace(c)) bare.Append(c);
        return bare.ToString();
    }

    /// <summary>What a terminal says by itself (its focus, its mouse, answers to queries): never typed text.</summary>
    private static readonly Regex Said = new(
        @"\G(?:\x1b\[[IO]|\x1b\[<[\d;]*[Mm]|\x1b\[[?>]?[\d;]*[cRn]|\x1b\[\?[\d;]*\$?[uy]|\x1b[P\]][^\x07\x1b]*(?:\x07|\x1b\\))",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>The terminal said all of it by itself.</summary>
    internal static bool IsReport(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes[0] != 0x1b) return false;
        var text = Encoding.UTF8.GetString(bytes);
        for (var i = 0; i < text.Length;)
        {
            if (Said.Match(text, i) is not { Success: true, Length: > 0 } said) return false;
            i += said.Length;
        }
        return true;
    }

    private const string PasteBegins = "\x1b[200~", PasteEnds = "\x1b[201~";

    /// <summary>The field after <paramref name="keys"/>; null when a key moves the cursor or does what only the program knows.</summary>
    private string? After(string? field, string keys, bool box)
    {
        var text = field is null ? null : new StringBuilder(field);
        for (var i = 0; i < keys.Length;)
        {
            var c = keys[i];
            if (c == '\x1b')
            {
                if (Said.Match(keys, i) is { Success: true } said) { i += said.Length; continue; }
                var rest = keys.AsSpan(i);
                if (rest.StartsWith(PasteBegins)) { _pasting = true; i += PasteBegins.Length; continue; }
                if (rest.StartsWith(PasteEnds)) { _pasting = false; i += PasteEnds.Length; continue; }
                // Alt+Enter and Shift+Enter: a new line in an agent's box.
                var line = rest.StartsWith("\x1b\r") ? 2 : rest.StartsWith("\x1b[13;2u") ? 7 : 0;
                if (line == 0 || !box)
                {
                    _acted = true;
                    return null;
                }
                text?.Append('\n');
                i += line;
                continue;
            }
            i++;
            switch (c)
            {
                case '\r' when !_pasting:
                    // An agent's box is empty after it. What a shell's line starts is anyone's guess.
                    _acted = true;
                    text = box ? new StringBuilder() : null;
                    break;
                case '\r' or '\n' when box || _pasting:
                    text?.Append('\n');
                    break;
                case '\x7f' or '\b':
                    if (text is { Length: > 0 })
                        text.Length -= text.Length > 1 && char.IsLowSurrogate(text[^1]) && char.IsHighSurrogate(text[^2]) ? 2 : 1;
                    break;
                default:
                    if (c < ' ')
                    {
                        _acted = true;
                        return null;
                    }
                    text?.Append(c);
                    break;
            }
        }
        return text?.ToString();
    }
}
