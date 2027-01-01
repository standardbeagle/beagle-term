using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.StateSummary;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// Which of a terminal's lines may be saved. One that holds a credential is left out whole, by the rule the last command has
/// (<see cref="ScreenRedactor.HoldsCredential"/>), and so is what was typed at a password prompt that showed it. A prompt that
/// shows nothing leaves nothing here to begin with.
/// </summary>
internal static partial class SavedLines
{
    internal const string LeftOut = "[not saved: this line may hold a password or a key]";

    /// <summary>No time limit: one thread kept waiting on a busy machine would decide the answer. What a match may cost is bounded by its shape.</summary>
    [GeneratedRegex(@"(?i)\b(password|passwd|passphrase|passcode|pin|(one-time|verification|security) code)\b[^:]{0,80}:\s*\S", RegexOptions.CultureInvariant)]
    internal static partial Regex AnsweredPrompt();

    [GeneratedRegex("\u001b\\[[0-9;:]*m", RegexOptions.CultureInvariant)]
    private static partial Regex Colour();

    [GeneratedRegex(@"^-----(?<edge>BEGIN|END) [A-Z ]*PRIVATE KEY-----", RegexOptions.CultureInvariant)]
    private static partial Regex KeyEdge();

    /// <summary>A line inside a printed private key: base64, or one of its headers.</summary>
    [GeneratedRegex(@"^(?:[A-Za-z0-9+/=]+|(?:Proc-Type|DEK-Info): .*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyBody();

    /// <param name="rows">What <see cref="PastText.Clean"/> kept: text and colours.</param>
    internal static string WithoutCredentials(string rows)
    {
        var lines = rows.Split("\r\n");
        var plain = Array.ConvertAll(lines, l => Colour().Replace(l, "").Trim());
        var left = new bool[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            if (KeyEdge().Match(plain[i]) is { Success: true } edge)
            {
                // Its other end may have scrolled away, or not be printed yet.
                left[i] = true;
                var step = edge.Groups["edge"].Value == "BEGIN" ? 1 : -1;
                for (var j = i + step; j >= 0 && j < lines.Length && !left[j] && KeyBody().IsMatch(plain[j]); j += step) left[j] = plain[j].Length > 0;
            }
            else if (!left[i] && plain[i].Length > 0) left[i] = HoldsCredential(plain[i]);
        }
        for (var i = 0; i < lines.Length; i++)
            if (left[i]) lines[i] = LeftOut;
        return string.Join("\r\n", lines);
    }

    /// <summary>What stands where a lent value was (<see cref="Secrets.SecretRedactor.RedactRows"/>): the value is gone, and a name is no credential.</summary>
    [GeneratedRegex("\u2039secret:[^\u203a\\s]{1,128}\u203a", RegexOptions.CultureInvariant)]
    private static partial Regex TakenOut();

    /// <summary>Whether a line, or a command, may not be kept.</summary>
    internal static bool HoldsCredential(string line)
    {
        line = TakenOut().Replace(line, " ");
        try { return ScreenRedactor.HoldsCredential(line) || AnsweredPrompt().IsMatch(line); }
        // No pattern here has a limit of its own, but a process can set one for all. Nobody knows then, so it is not kept.
        catch (RegexMatchTimeoutException) { return true; }
    }
}
