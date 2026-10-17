using System.Globalization;
using System.Text;

namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// Git blame operations.
/// </summary>
public sealed class GitBlameService : GitServiceBase
{
    public GitBlameService() { }

    public GitBlameService(ProcessRunnerDelegate processRunner) : base(processRunner) { }

    /// <summary>
    /// Returns per-line blame information for a file or line range.
    /// </summary>
    public async Task<GitBlameResult> GetBlame(
        string dir,
        string path,
        int? startLine = null,
        int? endLine = null,
        CancellationToken ct = default)
    {
        var args = new List<string> { "blame", "--porcelain" };
        if (startLine.HasValue && endLine.HasValue)
        { args.Add("-L"); args.Add($"{startLine},{endLine}"); }
        args.Add("--");
        args.Add(path);

        var result = await RunGitAsync(args, dir, ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return new GitBlameResult { Path = path };
        }

        return ParseBlameOutput(result.Stdout, path);
    }

    internal static GitBlameResult ParseBlameOutput(string output, string path)
    {
        var lines = new List<GitBlameLine>();
        var authors = new Dictionary<string, int>();
        var commitInfo = new Dictionary<string, (string author, string email, DateTime date)>();
        var seenHashes = new HashSet<string>();

        var outputLines = output.Split('\n');
        var i = 0;

        while (i < outputLines.Length)
        {
            var headerLine = outputLines[i];
            if (string.IsNullOrWhiteSpace(headerLine))
            {
                i++;
                continue;
            }

            // First line of a blame block: <hash> <orig-line> <final-line> [<num-lines>]
            var headerParts = headerLine.Split(' ');
            if (headerParts.Length < 3)
            {
                i++;
                continue;
            }

            var hash = headerParts[0];
            if (hash.Length < 40)
            {
                i++;
                continue;
            }

            int.TryParse(headerParts[1], CultureInfo.InvariantCulture, out var origLine);
            int.TryParse(headerParts[2], CultureInfo.InvariantCulture, out var finalLine);
            var isRepeated = seenHashes.Contains(hash);

            i++;

            var author = "";
            var email = "";
            var date = DateTime.MinValue;
            string? origPath = null;
            string content = "";

            // Parse header fields until we hit the tab-prefixed content line
            while (i < outputLines.Length)
            {
                var line = outputLines[i];

                if (line.StartsWith('\t'))
                {
                    content = line[1..];
                    i++;
                    break;
                }

                if (line.StartsWith("author ", StringComparison.Ordinal))
                    author = line["author ".Length..];
                else if (line.StartsWith("author-mail ", StringComparison.Ordinal))
                    email = line["author-mail ".Length..].Trim('<', '>');
                else if (line.StartsWith("author-time ", StringComparison.Ordinal))
                {
                    if (long.TryParse(line["author-time ".Length..], CultureInfo.InvariantCulture, out var epoch))
                        date = DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime;
                }
                else if (line.StartsWith("filename ", StringComparison.Ordinal))
                    origPath = line["filename ".Length..];

                i++;
            }

            // For repeated entries, reuse cached commit info
            if (isRepeated && commitInfo.TryGetValue(hash, out var cached))
            {
                if (string.IsNullOrEmpty(author)) author = cached.author;
                if (string.IsNullOrEmpty(email)) email = cached.email;
                if (date == DateTime.MinValue) date = cached.date;
            }
            else if (!isRepeated)
            {
                commitInfo[hash] = (author, email, date);
            }

            seenHashes.Add(hash);

            if (!authors.TryGetValue(author, out _))
                authors[author] = 0;
            authors[author]++;

            lines.Add(new GitBlameLine
            {
                Hash = hash,
                ShortHash = hash.Length >= 8 ? hash[..8] : hash,
                Author = author,
                AuthorEmail = email,
                AuthorDate = date,
                LineNumber = finalLine,
                Content = content,
                OriginalPath = origPath,
                OriginalLineNumber = origLine,
                IsRepeated = isRepeated,
            });
        }

        return new GitBlameResult
        {
            Path = path,
            Lines = lines,
            Authors = authors,
        };
    }
}
