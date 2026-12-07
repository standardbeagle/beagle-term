using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Strata;
using Strata.Css;
using Strata.Properties.Styling;

namespace BeagleTerm.PowerShell.Styling;

/// <summary>One problem in a user stylesheet, where it is and what the parser did about it.</summary>
public sealed record StyleDiagnostic(int Line, int Column, int Length, string Severity, string Message, string? Recovery);

/// <summary>
/// A user's object stylesheet, parsed by Strata (<c>StandardBeagle.Strata.Css</c>) against the styling and layout
/// properties. Parsing recovers like a browser — a bad declaration is dropped and reported with its line and column,
/// the rest applies — so a half-typed rule never blanks every result.
///
/// <para>
/// Parsed sheets are cached by the hash of their text (a handful at most): every render names the sheet it wants by
/// sending it, the daemon does not hold "the" stylesheet — the GUI's settings are its one home, and a hot reload is
/// just the next render carrying the new text.
/// </para>
/// </summary>
public sealed class ObjectStylesheet
{
    /// <summary>The longest stylesheet accepted (a settings value is at most 64K characters).</summary>
    public const int MaxChars = 48 * 1024;

    private const int CacheEntries = 8;

    internal static readonly IPropertyRegistry Registry = CreateRegistry();
    private static readonly ConcurrentDictionary<string, ObjectStylesheet> Cache = new(StringComparer.Ordinal);

    public IStylesheet Sheet { get; }
    public IReadOnlyList<StyleDiagnostic> Diagnostics { get; }

    private ObjectStylesheet(IStylesheet sheet, IReadOnlyList<StyleDiagnostic> diagnostics)
    {
        Sheet = sheet;
        Diagnostics = diagnostics;
    }

    private static IPropertyRegistry CreateRegistry()
    {
        var registry = StylingProperties.CreateRegistry();
        LayoutProperties.RegisterAll(registry);
        return registry;
    }

    /// <summary>Parses <paramref name="css"/> (cached), or answers why it cannot (too long).</summary>
    public static ObjectStylesheet Parse(string? css)
    {
        css ??= "";
        if (css.Length > MaxChars)
            return new ObjectStylesheet(Empty.Sheet,
                [new StyleDiagnostic(1, 1, 0, "error", $"The stylesheet is longer than {MaxChars} characters", "nothing was applied")]);

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(css)));
        if (Cache.TryGetValue(key, out var cached)) return cached;

        var result = new CssStylesheetParser(new CssSelectorLanguage(), Registry).Parse(css);
        var parsed = new ObjectStylesheet(result.Stylesheet, result.Diagnostics
            .Select(d => new StyleDiagnostic(d.Line, d.Column, d.Length,
                d.Severity == CssDiagnosticSeverity.Error ? "error" : "warning", d.Message, d.Recovery))
            .ToList());

        if (Cache.Count >= CacheEntries) Cache.Clear();
        Cache[key] = parsed;
        return parsed;
    }

    private static readonly Lazy<ObjectStylesheet> EmptyLazy = new(() =>
    {
        var result = new CssStylesheetParser(new CssSelectorLanguage(), Registry).Parse("");
        return new ObjectStylesheet(result.Stylesheet, []);
    });

    /// <summary>A sheet with no rules.</summary>
    public static ObjectStylesheet Empty => EmptyLazy.Value;
}
