using System.Globalization;
using System.Net;
using System.Reflection;

namespace BeagleTerm.App.Browser;

/// <summary>
/// Which hosts are one site: those under one name somebody registered (<c>example.co.uk</c>). The names under which people
/// register (<c>co.uk</c>, <c>github.io</c>) are Mozilla's Public Suffix List, embedded as it is published.
/// </summary>
internal static class PublicSuffixes
{
    private sealed record Rules(HashSet<string> Plain, HashSet<string> Wildcards, HashSet<string> Exceptions);

    private static readonly Lazy<Rules> List = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("public_suffix_list.dat")
            ?? throw new InvalidOperationException("public_suffix_list.dat is not embedded");
        using var reader = new StreamReader(stream);
        var rules = new Rules(new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        var idn = new IdnMapping();
        while (reader.ReadLine() is { } line)
        {
            var rule = line.Trim();
            if (rule.Length == 0 || rule.StartsWith("//", StringComparison.Ordinal)) continue;
            var (set, name) = rule[0] == '!' ? (rules.Exceptions, rule[1..])
                : rule.StartsWith("*.", StringComparison.Ordinal) ? (rules.Wildcards, rule[2..])
                : (rules.Plain, rule);
            set.Add(name.All(char.IsAscii) ? name : idn.GetAscii(name));
        }
        return rules;
    });

    /// <summary>The registered name <paramref name="host"/> is under; the host itself when it is an address or a public suffix.</summary>
    /// <param name="host">Lower case, in ASCII (<see cref="Uri.IdnHost"/>).</param>
    public static string SiteOf(string host)
    {
        if (IPAddress.TryParse(host, out _)) return host;
        var labels = host.Split('.');
        var suffix = SuffixLabels(labels);
        return suffix >= labels.Length ? host : string.Join('.', labels[^(suffix + 1)..]);
    }

    public static bool IsPublicSuffix(string host)
    {
        if (IPAddress.TryParse(host, out _)) return false;
        var labels = host.Split('.');
        return SuffixLabels(labels) >= labels.Length;
    }

    private static int SuffixLabels(string[] labels)
    {
        var rules = List.Value;
        for (var i = 0; i < labels.Length; i++)
        {
            var name = string.Join('.', labels[i..]);
            if (rules.Exceptions.Contains(name)) return labels.Length - i - 1;
            if (rules.Plain.Contains(name)) return labels.Length - i;
            if (i + 1 < labels.Length && rules.Wildcards.Contains(string.Join('.', labels[(i + 1)..]))) return labels.Length - i;
        }
        return 1; // the list's own default: the last label
    }
}
