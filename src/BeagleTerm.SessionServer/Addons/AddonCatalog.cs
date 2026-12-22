using System.Text.Json;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// A program the Add form offers (docs/features/addons.md, "Browse programs"): what it is, the command line that makes it
/// an add-on, and where it was found on this host. Offered only; nothing here is ever started or declared by itself.
/// </summary>
/// <param name="Path">The program on this host, or null: offered, not installed.</param>
/// <param name="Source">Where it comes from: <c>bundled</c> (BeagleTerm knows it), <c>offer</c> (its installer said so) or
/// <c>program</c> (an executable in the user's own program directories; nothing is known of what it does).</param>
internal sealed record AddonOffer(string Name, string Command, IReadOnlyList<string> Args, string? About, string? Get, string? Path, string Source)
{
    public object Wire() => new
    {
        name = Name, command = Command, args = Args, about = About, get = Get, path = Path, installed = Path is not null, source = Source,
    };
}

/// <summary>
/// What a host has that could be an add-on: the ones BeagleTerm knows, the ones a program's installer described
/// (<c>&lt;plugins&gt;/addon-offers/*.json</c>: <c>{name, command, args?, about?}</c>), and the executables in the user's own
/// program directories. Read when asked, bounded, and nothing found is run.
/// </summary>
internal static class AddonCatalog
{
    internal const string OffersDirectoryName = "addon-offers";
    internal const int MaxOffers = 64;
    internal const int MaxPrograms = 200;
    private const int MaxOfferBytes = 8 * 1024;

    /// <summary>The add-ons BeagleTerm knows by name. Off until the user chooses one.</summary>
    internal static readonly IReadOnlyList<AddonOffer> Bundled =
    [
        new("ai-usage", "ai-usage", ["--status"],
            "What is left on each AI account you are signed in to, kept up to date on the status bar",
            "github.com/standardbeagle/beagle-term-utils", null, "bundled"),
    ];

    /// <param name="resolve">The program a command names on this host (<see cref="IAddonHost.Resolve"/>).</param>
    public static IReadOnlyList<AddonOffer> List(string offersDirectory, IReadOnlyList<string> programDirectories, Func<string, string?> resolve)
    {
        var found = new List<AddonOffer>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var offer in Bundled.Concat(Described(offersDirectory)))
            if (names.Add(offer.Name))
                found.Add(resolve(offer.Command) is { } onPath ? offer with { Path = onPath }
                    // The server's PATH is not a login shell's: found only in the user's own directories, it is offered by its path.
                    : InDirectories(offer.Command, programDirectories) is { } own ? offer with { Path = own, Command = own }
                    : offer);
        foreach (var file in Programs(programDirectories))
            if (names.Add(System.IO.Path.GetFileNameWithoutExtension(file)))
                found.Add(new AddonOffer(System.IO.Path.GetFileNameWithoutExtension(file), file, [], null, null, file, "program"));
        return found;
    }

    private static string? InDirectories(string command, IReadOnlyList<string> directories) =>
        command.Contains('/') || command.Contains('\\') ? null
        : AddonRules.Resolve(command, string.Join(System.IO.Path.PathSeparator, directories), File.Exists, OperatingSystem.IsWindows(),
            home: "", Environment.GetEnvironmentVariable("PATHEXT"));

    private static IEnumerable<AddonOffer> Described(string directory)
    {
        foreach (var file in Files(directory, "*.json", MaxOffers))
        {
            AddonOffer? offer = null;
            try
            {
                if (AddonConfigFile.ReadBounded(file, MaxOfferBytes) is { } text) offer = Parse(text);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                ServerLog.Log($"addons: offer {System.IO.Path.GetFileName(file)} not read ({ex.GetType().Name})");
            }
            if (offer is not null) yield return offer;
        }
    }

    internal static AddonOffer? Parse(string text)
    {
        using var doc = JsonDocument.Parse(text);
        var o = doc.RootElement;
        if (o.ValueKind != JsonValueKind.Object) return null;
        string? Text(string key, int max) =>
            o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            && s.Length <= max && !s.Any(char.IsControl) ? s : null;
        if (Text("name", 48) is not { } name || !AddonEntry.IsValidName(name) || Text("command", 1024) is not { } command) return null;
        var args = new List<string>();
        if (o.TryGetProperty("args", out var list))
        {
            // Never a shortened command line: what is offered is what its author wrote, or nothing.
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > AddonEntry.MaxArgs) return null;
            foreach (var a in list.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.String || a.GetString() is not { Length: <= 1024 } s || s.Any(char.IsControl)) return null;
                args.Add(s);
            }
        }
        // Every client may list the offers: one with a credential in its command is not offered at all.
        string[] words = [command, .. args];
        if (!AddonRules.ShownArgs(words).SequenceEqual(words)) return null;
        return new AddonOffer(name, command, args, Text("about", AddonEntry.MaxAboutChars), Text("get", 200), null, "offer");
    }

    private static IEnumerable<string> Programs(IReadOnlyList<string> directories) =>
        directories.SelectMany(d => Files(d, "*", MaxPrograms * 4)).Where(IsProgram)
            .OrderBy(f => System.IO.Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).Take(MaxPrograms);

    private static bool IsProgram(string file)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return System.IO.Path.GetExtension(file).ToLowerInvariant() is ".exe" or ".cmd" or ".bat" or ".com";
            return (File.GetUnixFileMode(file) & UnixFileMode.UserExecute) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static IReadOnlyList<string> Files(string directory, string pattern, int max)
    {
        try { return Directory.Exists(directory) ? Directory.EnumerateFiles(directory, pattern).Take(max).Order(StringComparer.Ordinal).ToList() : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }
}
