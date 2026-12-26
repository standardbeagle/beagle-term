using System.Globalization;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The backlog's settings on this host, from <c>backlog.kdl</c> beside <c>backlog.db</c>: <c>plans "on"</c>
/// (docs/design/backlog/READY.md) and <c>max-running "3"</c> (DESIGN.md §4). A file, and it wins over the variables, because a variable
/// does not hold: a live upgrade's daemon has the environment of the daemon before it, whatever the deploy sets, and one started by a
/// connect after a crash has none of it. Read once, at the start.
/// </summary>
/// <param name="PlansFirst">Whether an item needs a plan before it starts.</param>
/// <param name="MaxRunning">The most agents at once, items and chat threads together.</param>
internal sealed record BacklogSettings(bool PlansFirst, int MaxRunning)
{
    internal const string FileName = "backlog.kdl";
    internal const string PlansVariable = "BEAGLE_BACKLOG_PLANS";
    internal const string MaxRunningVariable = "BEAGLE_BACKLOG_MAX_RUNNING";
    internal const int MostRunning = 64;

    /// <summary>
    /// What the file says; for what it leaves out the variable, then the default. A file that is there and can't be understood counts as
    /// plans on: an item that waits is put right by mending the file, an agent that began is not.
    /// </summary>
    internal static BacklogSettings Read(string directory, Func<string, string?> variable, Action<string> log)
    {
        var max = int.TryParse(variable(MaxRunningVariable), out var n) && n > 0 ? Math.Min(n, MostRunning) : BacklogService.DefaultMaxRunning;
        var without = new BacklogSettings(variable(PlansVariable) == "on", max);
        try { return Parse(File.ReadAllText(Path.Combine(directory, FileName)), without); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return without; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            log($"{FileName} can't be used, so items wait for a plan and at most {max} run at once: {(ex is FormatException ? ex.Message : ex.GetType().Name)}");
            return without with { PlansFirst = true };
        }
    }

    private static BacklogSettings Parse(string text, BacklogSettings settings)
    {
        var reader = new KdlReader(text);
        while (reader.TryReadNode(out var node, out var value))
        {
            settings = node switch
            {
                "plans" => settings with { PlansFirst = value switch { "on" => true, "off" => false, _ => throw new FormatException("plans is \"on\" or \"off\", in quotes") } },
                "max-running" => settings with
                {
                    MaxRunning = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is > 0 and <= MostRunning
                        ? n : throw new FormatException($"max-running is a number from 1 to {MostRunning}, in quotes"),
                },
                // A setting of a newer build is passed over.
                _ => settings,
            };
            reader.ReadMoreArguments([]);
            reader.SkipBlock();
        }
        return reader.IsAtEnd() ? settings : throw new FormatException("every line is a setting such as  plans \"on\"");
    }
}
