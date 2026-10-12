using System.Text.RegularExpressions;
using BeagleTerm.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Converters;

/// <summary>
/// An <c>execute</c> row action is fixed command text plus named properties, which the frontend
/// appends as quoted literals. It must never be a template the row's own text is substituted
/// into: <c>Invoke-Item "{FullName}"</c> ran a <c>$(...)</c> found in a file's name.
/// </summary>
public class ObjectActionInvariantTests
{
    private static readonly Regex ExecuteAction =
        new(@"ActionType\s*=\s*""execute""\s*,\s*Value\s*=\s*""(?<value>(?:[^""\\]|\\.)*)""(?<rest>[^}]*)}", RegexOptions.Compiled);

    [Fact]
    public void NoExecuteAction_SubstitutesRowTextIntoItsCommand()
    {
        var repoRoot = FindRepoRoot();
        var found = 0;
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
            foreach (Match match in ExecuteAction.Matches(File.ReadAllText(file)))
            {
                found++;
                var value = match.Groups["value"].Value;
                if (value.Contains('{') || value.Contains('$') || value.Contains('"') || value.Contains('`'))
                    offenders.Add($"{Path.GetRelativePath(repoRoot, file)}: {value}");
            }
        }

        // The scan must be looking at something, or it proves nothing.
        Assert.True(found >= 10, $"expected to find the execute actions, found {found}");
        Assert.Empty(offenders);
    }

    [Fact]
    public void FileAndDirectoryActions_PassThePathAsAnArgument()
    {
        var execute = ObjectTypeConverterHelpers.FileActions
            .Concat(ObjectTypeConverterHelpers.DirectoryActions)
            .Where(a => a.ActionType == "execute")
            .ToList();

        Assert.NotEmpty(execute);
        Assert.All(execute, a =>
        {
            Assert.Equal(["FullName"], a.Arguments);
            Assert.EndsWith("-LiteralPath", a.Value);
        });
        // View opens an overlay; it was an `execute` of text only the prompt understands.
        Assert.Contains(ObjectTypeConverterHelpers.FileActions, a => a is { ActionType: "view", Value: "{FullName}" });
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "BeagleTerm.sln")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("Could not locate the repository root");
    }
}
