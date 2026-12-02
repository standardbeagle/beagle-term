using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Templates;

/// <summary>
/// Reads agent templates from one directory, fresh on every call (a template is edited by hand and
/// should apply on the next start, with nothing to reload). Read-only: the daemon never writes here.
///
/// <para>
/// Every read is bounded before it allocates: a file over <see cref="AgentTemplateLimits.MaxFileBytes"/>
/// is refused by its length, at most <see cref="AgentTemplateLimits.MaxDirectoryEntries"/> entries are
/// looked at and <see cref="AgentTemplateLimits.MaxTemplates"/> read. A bad file is a
/// <see cref="AgentTemplateProblem"/> in the listing — name and reason — and never fails the others.
/// </para>
/// </summary>
internal sealed class AgentTemplateStore(Func<string> directory)
{
    /// <summary>The daemon's store: <see cref="BeagleTermPaths.TemplatesDirectory"/>, resolved on each use.</summary>
    public static AgentTemplateStore ForHost() => new(() => BeagleTermPaths.TemplatesDirectory(PathSettings.Current));

    public string Directory => directory();

    public sealed record Listing(string Directory, IReadOnlyList<AgentTemplate> Templates, IReadOnlyList<AgentTemplateProblem> Problems);

    /// <summary>Every template, ordered by name (case-insensitive, then ordinal), and every file that is not one.</summary>
    public Listing List()
    {
        var dir = directory();
        var templates = new List<AgentTemplate>();
        var problems = new List<AgentTemplateProblem>();
        if (!System.IO.Directory.Exists(dir)) return new Listing(dir, templates, problems);

        List<string> files;
        var truncatedScan = false;
        try
        {
            files = [];
            var seen = 0;
            foreach (var path in System.IO.Directory.EnumerateFiles(dir, "*" + AgentTemplateParser.FileExtension, SearchOption.TopDirectoryOnly))
            {
                if (++seen > AgentTemplateLimits.MaxDirectoryEntries) { truncatedScan = true; break; }
                // EnumerateFiles' pattern also matches ".kdlx" on Windows (8.3 rules); be exact.
                if (path.EndsWith(AgentTemplateParser.FileExtension, StringComparison.OrdinalIgnoreCase)) files.Add(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"template.list: cannot read {dir}: {ex.GetType().Name}: {ex.Message}");
            problems.Add(new AgentTemplateProblem("", dir, "the templates directory could not be read"));
            return new Listing(dir, templates, problems);
        }

        files.Sort((a, b) => CompareNames(NameOf(a), NameOf(b)));
        if (truncatedScan)
            problems.Add(new AgentTemplateProblem("", dir,
                $"more than {AgentTemplateLimits.MaxDirectoryEntries} files; only the first ones found were looked at"));
        if (files.Count > AgentTemplateLimits.MaxTemplates)
        {
            foreach (var skipped in files.Skip(AgentTemplateLimits.MaxTemplates))
                problems.Add(new AgentTemplateProblem(NameOf(skipped), Path.GetFileName(skipped),
                    $"not read: more than {AgentTemplateLimits.MaxTemplates} templates"));
            files.RemoveRange(AgentTemplateLimits.MaxTemplates, files.Count - AgentTemplateLimits.MaxTemplates);
        }

        foreach (var path in files)
        {
            var name = NameOf(path);
            if (TryLoad(path, name, out var template, out var reason)) templates.Add(template!);
            else problems.Add(new AgentTemplateProblem(name, Path.GetFileName(path), reason!));
        }
        return new Listing(dir, templates, problems);
    }

    public enum Lookup { Found, NotFound, Invalid }

    /// <summary>
    /// The template <paramref name="name"/>: its own file, read directly (no listing). A name that is
    /// not a valid template name is <see cref="Lookup.NotFound"/> — it is never turned into a path.
    /// </summary>
    public Lookup TryGet(string? name, out AgentTemplate? template, out string? reason)
    {
        template = null;
        reason = null;
        if (!AgentTemplateParser.IsValidName(name)) return Lookup.NotFound;
        var path = Path.Combine(directory(), name + AgentTemplateParser.FileExtension);
        if (!File.Exists(path)) return Lookup.NotFound;
        return TryLoad(path, name!, out template, out reason) ? Lookup.Found : Lookup.Invalid;
    }

    private static bool TryLoad(string path, string name, out AgentTemplate? template, out string? reason)
    {
        template = null;
        reason = null;
        string text;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length > AgentTemplateLimits.MaxFileBytes)
            {
                reason = $"the file is larger than {AgentTemplateLimits.MaxFileBytes / 1024} KB";
                return false;
            }
            // Bounded by the cap even if the file grows between the length check and the read.
            var buffer = new byte[Math.Min(stream.Length, AgentTemplateLimits.MaxFileBytes) + 1];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0) read += n;
            if (read > AgentTemplateLimits.MaxFileBytes)
            {
                reason = $"the file is larger than {AgentTemplateLimits.MaxFileBytes / 1024} KB";
                return false;
            }
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(buffer, 0, read);
            if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        }
        catch (DecoderFallbackException)
        {
            reason = "the file is not UTF-8 text";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"template: cannot read {path}: {ex.GetType().Name}: {ex.Message}");
            reason = "the file could not be read";
            return false;
        }

        try
        {
            template = AgentTemplateParser.Parse(name, text);
            return true;
        }
        catch (AgentTemplateException ex)
        {
            ServerLog.Log($"template: {path} refused: {ex.Message}");
            reason = ex.Message;
            return false;
        }
    }

    private static string NameOf(string path) => Path.GetFileNameWithoutExtension(path);

    internal static int CompareNames(string a, string b)
    {
        var c = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        return c != 0 ? c : string.CompareOrdinal(a, b);
    }
}
