using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.App;

/// <summary>
/// The one rule for what the native window channel admits: a message is dispatched only when it carries
/// this window's key, and only the app's own page, as the window's top document, can put the key together.
///
/// <para>
/// The channel's inbound side does not name the document a message came from (Photino hands over the text
/// alone), and the web engines differ in which frames they give it to. So the key has two halves, and each
/// reaches the page by a way that proves one thing about it:
/// <list type="bullet">
/// <item><b>The origin half</b> is read from <see cref="Route"/> on the page's own origin
/// (<see cref="PackagedResourceServer"/>). A document of any other origin cannot read the answer: it carries no
/// CORS header. That holds for a page the window was navigated to as much as for one in a frame.</item>
/// <item><b>The top half</b> is posted on the channel's outbound side, whose one destination on every platform
/// is the top document (script evaluated in the main frame on WebKit, <c>PostWebMessageAsString</c> on WebView2).
/// The page asks for it with <c>window:hello</c>. Whoever asks, a document in a frame does not hear the answer.</item>
/// </list>
/// Neither half is of use alone, so nothing depends on who said hello or on what the window shows by the time
/// the answer is posted.
/// </para>
/// <para>
/// The key is random, lives as long as this process, and is never logged: not by a refusal (which logs a
/// count), and not by Photino's own message logging (<see cref="PhotinoTransport"/> silences it for the
/// reply). A reloaded page asks again and gets the same key, so what the page before it had in flight is
/// still admitted. The WebSocket transports are not concerned: they check the Origin and a token.
/// </para>
/// <para>
/// A window opened on a dev server's URL (<c>--dev-url</c>) has no origin of ours to read from, so its key is
/// the top half alone (<c>ownOrigin: false</c>). Not supported: a page older than this class in front of this backend
/// (its files put back under a running app and the page reloaded). All it sends is refused until the app is restarted.
/// The other way round works: messages.ts opens the channel without a key when an older backend answers its hello.
/// </para>
/// </summary>
internal sealed class WindowPageKey
{
    /// <summary>Where the page reads the origin half (messages.ts).</summary>
    internal const string Route = "/window-key";

    /// <summary>What every hello starts with (messages.ts). Its correlation id is only for a backend older than this.</summary>
    internal const string HelloPrefix = "{\"type\":\"window:hello\"";
    private const int MaxHelloChars = 256;

    private readonly string _key;
    private readonly byte[] _keyBytes;
    private readonly Action<string> _log;
    private int _replyPending;
    private long _refused;

    public WindowPageKey(Action<string>? log = null, bool ownOrigin = true)
    {
        var origin = ownOrigin ? NewHalf() : "";
        var top = NewHalf();
        _key = origin + top;
        _keyBytes = Encoding.ASCII.GetBytes(_key);
        _log = log ?? (line => DiagnosticLog.Log(line));
        // An object, never a bare word: loaded as a script by another origin it is a syntax error, and says nothing.
        OriginHalf = ownOrigin ? "{\"half\":\"" + origin + "\"}" : null;
        Reply = "{\"type\":\"window:key\",\"payload\":{\"half\":\"" + top + "\",\"originHalf\":" + (ownOrigin ? "true" : "false") + "}}";
    }

    private static string NewHalf() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>The JSON <see cref="Route"/> answers with; null when the page is not on an origin of ours. Secret.</summary>
    internal string? OriginHalf { get; }

    /// <summary>The message that tells the top document its half, and whether the other is needed. Secret: it must not be logged.</summary>
    internal string Reply { get; }

    internal long Refused => Interlocked.Read(ref _refused);

    /// <summary>
    /// The message to dispatch, or null when there is none: a hello (<paramref name="replyDue"/> says whether to
    /// send <see cref="Reply"/>), or a message without the key, which is refused.
    /// </summary>
    public string? Admit(string raw, out bool replyDue)
    {
        replyDue = false;
        if (HasKey(raw)) return raw[(_key.Length + 1)..];

        if (raw.Length <= MaxHelloChars && raw.StartsWith(HelloPrefix, StringComparison.Ordinal))
        {
            // One reply queued at a time: any number of hellos cannot fill the outbound queue.
            replyDue = Interlocked.Exchange(ref _replyPending, 1) == 0;
            return null;
        }

        var refused = Interlocked.Increment(ref _refused);
        // The first, then each power of two: a page that keeps sending cannot fill the log.
        if ((refused & (refused - 1)) == 0)
            _log($"[WindowPageKey] refused a window message without the page's key ({refused} so far)");
        return null;
    }

    /// <summary>Called when <see cref="Reply"/> leaves the queue (or could not be queued): the next hello is answered again.</summary>
    public void ReplyTaken() => Interlocked.Exchange(ref _replyPending, 0);

    private bool HasKey(string raw)
    {
        if (raw.Length <= _key.Length || raw[_key.Length] != ' ') return false;
        Span<byte> given = stackalloc byte[_keyBytes.Length];
        for (var i = 0; i < given.Length; i++)
        {
            if (raw[i] > 0x7F) return false;
            given[i] = (byte)raw[i];
        }
        return CryptographicOperations.FixedTimeEquals(given, _keyBytes);
    }
}
