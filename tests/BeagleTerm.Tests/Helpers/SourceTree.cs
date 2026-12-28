namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// The source tree the tests run in, for a test that reads source files. Found from where the tests run, never from
/// <c>[CallerFilePath]</c>: that is the path on the machine that compiled them, and CI compiles once and runs the
/// tests on other machines, whose checkout may be in another folder. A build written outside the checkout
/// (<c>IsolatedBuildRoot</c>) has no tree above it: whoever runs one names the checkout in <see cref="Variable"/>.
/// </summary>
internal static class SourceTree
{
    public const string Variable = "BEAGLE_CHECKOUT";

    private static readonly Lazy<string> Found = new(() =>
        Above(AppContext.BaseDirectory)
        ?? (Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } named ? Above(named) : null)
        ?? throw new InvalidOperationException($"No BeagleTerm.sln above {AppContext.BaseDirectory}; name the checkout in {Variable}"));

    public static string Root => Found.Value;

    private static string? Above(string folder)
    {
        var dir = new DirectoryInfo(folder);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName;
    }
}
