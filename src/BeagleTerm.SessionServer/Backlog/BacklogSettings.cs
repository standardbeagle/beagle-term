using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The backlog's settings on this host, from <c>backlog.kdl</c> beside <c>backlog.db</c>: today only <c>plans "on"</c>
/// (docs/design/backlog/READY.md). A file, because a variable does not hold: a live upgrade's daemon has the environment of the
/// daemon before it, whatever the deploy sets, and one started by a connect after a crash has none of it. Read once, at the start.
/// </summary>
internal static class BacklogSettings
{
    internal const string FileName = "backlog.kdl";
    internal const string PlansVariable = "BEAGLE_BACKLOG_PLANS";

    /// <summary>
    /// Whether an item needs a plan before it starts. The variable decides when it is set, then the file; neither: no. A file that is
    /// there and can't be understood counts as yes: an item that waits is put right by mending the file, an agent that began is not.
    /// </summary>
    internal static bool PlansFirst(string directory, string? variable, Action<string> log)
    {
        if (!string.IsNullOrWhiteSpace(variable)) return variable == "on";
        try { return Plans(File.ReadAllText(Path.Combine(directory, FileName))); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            log($"{FileName} can't be used, so items wait for a plan: {(ex is FormatException ? ex.Message : ex.GetType().Name)}");
            return true;
        }
    }

    private static bool Plans(string text)
    {
        var on = false;
        var reader = new KdlReader(text);
        while (reader.TryReadNode(out var node, out var value))
        {
            if (node == "plans")
                on = value switch { "on" => true, "off" => false, _ => throw new FormatException("plans is \"on\" or \"off\", in quotes") };
            // A setting of a newer build is passed over.
            reader.ReadMoreArguments([]);
            reader.SkipBlock();
        }
        return reader.IsAtEnd() ? on : throw new FormatException("every line is a setting such as  plans \"on\"");
    }
}
