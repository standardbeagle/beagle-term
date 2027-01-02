using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Secrets;

namespace BeagleTerm.SessionServer.Proof;

/// <summary>
/// Takes private things out of a text that is handed in as proof: the values of stored secrets, this computer's name, the user's home folder
/// and the names the user listed. Pictures inside a page and videos can't be read here; for those the agent is told what may not be in them.
/// </summary>
internal static partial class ProofText
{
    internal const string Withheld = "[private]";

    internal static (string Text, int Withheld) Clean(string text, IReadOnlyList<string> names, string? machine = null, string? home = null)
    {
        machine ??= Environment.MachineName;
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var count = 0;
        // What a page carries as data is no text: a short name can stand in it by chance.
        var cleaned = string.Concat(Data().Split(text).Zip(Data().Matches(text).Select(m => m.Value).Append(""), (said, data) => Of(said) + data));
        return (cleaned, count);

        string Of(string said)
        {
            var redacted = SecretText.RedactHtml(SecretText.Redact(said));
            if (redacted != said) count++;
            if (home.Length > 3) redacted = Replace(redacted, Regex.Escape(home) + @"(?![\w-])", "~");
            if (machine is { Length: > 3 } && !machine.Equals("localhost", StringComparison.OrdinalIgnoreCase)) redacted = Replace(redacted, Whole(machine), Withheld);
            return names.Aggregate(redacted, (t, name) => Replace(t, Whole(name), Withheld));
        }

        string Replace(string t, string pattern, string with) =>
            Regex.Replace(t, pattern, _ => { count++; return with; }, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

        static string Whole(string name) => $@"(?<!\w){Regex.Escape(name)}(?!\w)";
    }

    [GeneratedRegex(@"data:[\w/+.-]+;base64,[A-Za-z0-9+/=]+", RegexOptions.CultureInvariant, 5000)]
    private static partial Regex Data();
}
