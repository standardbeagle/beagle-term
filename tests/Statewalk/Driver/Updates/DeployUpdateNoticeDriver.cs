using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Text.Json;
using BeagleTerm.App.Updates;
using Microsoft.Extensions.Time.Testing;
using Pwsh = System.Management.Automation.PowerShell;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/deploy-update-notice.kdl: the window's real <see cref="UpdateNotice"/> and the push's real functions, taken out of
/// scripts/push-windows-apply.ps1, on one clock and a folder of files.
///
/// Bindings: the push's moves are looks of Step-UpdateNotice, for an end of its wait every 5 seconds of the test clock until it says that it
/// goes ahead. A window that shows nothing is one no page has asked. An answer to an earlier notice is written as the window writes it.
/// Observed: the push by what it said and by the notice file, the warning by what the page was told last, the answer by its file and by
/// whether the push has read it.
/// </summary>
sealed class DeployUpdateNoticeDriver : IScenarioDriver
{
    public const string Fixture = "a-window-a-push-would-close";
    private static readonly string[] Functions = ["Write-UpdateNotice", "Start-UpdateNotice", "Step-UpdateNotice", "Stop-UpdateNotice"];
    private static readonly Lazy<Runspace> s_runspace = new(OpenRunspace);

    private readonly string _dir;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly UpdateNotice _window;
    private UpdateNotice.Pending? _shown;
    private Hashtable? _push;
    private string? _why;
    private bool _killed;

    public DeployUpdateNoticeDriver(string directory)
    {
        _dir = directory;
        Directory.CreateDirectory(_dir);
        _window = new UpdateNotice(_dir, _time);
        _window.Changed += (n, _) => _shown = n;
    }

    public void Dispose() => _window.Dispose();

    public Task<Reply> PerformAsync(Request r)
    {
        try { return Task.FromResult(Perform(r)); }
        catch (Exception ex) { return Task.FromResult(Reply.Fault(ex.ToString())); }
    }

    private Reply Perform(Request r)
    {
        switch (r.Action)
        {
            case "writeNotice":
                _push = (Hashtable)Call("Start-UpdateNotice", _dir, Now, 10.0, 60.0, 900.0, 3600.0)!;
                return Reply.Done();
            case "readNow" or "readDelay" or "readWait":
                Look();
                return Reply.Done();
            case "notShown":
                return GoesAhead(TimeSpan.FromSeconds(10), "not-shown");
            case "minuteEnds":
                return GoesAhead(TimeSpan.FromSeconds(60), "unanswered");
            case "delayEnds":
                return GoesAhead(TimeSpan.FromMinutes(15), "delay-over");
            case "hourEnds":
                return GoesAhead(TimeSpan.FromHours(1), "limit");
            case "kill":
                _killed = true;
                return Reply.Done();
            case "show":
                _window.PageAsks();
                return Reply.Done();
            case "showAfterEarlier":
                Look();
                _window.PageAsks();
                return Reply.Done();
            case "takeAway":
                _time.Advance(_killed ? UpdateNotice.StaleAfter + UpdateNotice.LookEvery : UpdateNotice.LookEvery);
                return Reply.Done();
            case "pressForEarlier":
                File.WriteAllText(AnswerFile, """{"id":"an-earlier-notice","choice":"now","press":"p0"}""");
                return Reply.Done();
            case "chooseNow" or "chooseDelay" or "chooseWait" or "chooseTooLate":
                _window.Answer(_shown?.Id, r.Action switch { "chooseDelay" => "delay", "chooseWait" => "wait", _ => "now" });
                return Reply.Done();
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Warning" => _shown is null ? "Plain" : "Shown",
        "Answer" => Answer(),
        _ => Push(),
    }));

    private string Push()
    {
        if (_push is null) return "Starting";
        if (_why is not null)
        {
            if (File.Exists(NoticeFile)) return "its notice is left behind";
            return _why switch { "told" => "Told", "unanswered" or "not-shown" => "Unasked", "delay-over" or "limit" => "TimeOver", _ => _why };
        }
        if (_killed) return "Killed";
        using var notice = JsonDocument.Parse(File.ReadAllText(NoticeFile));
        return notice.RootElement.GetProperty("choice").GetString() switch { null => "Asking", "delay" => "Delayed", "wait" => "Waiting", var other => other };
    }

    private string Answer()
    {
        if (!File.Exists(AnswerFile)) return "None";
        using var answer = JsonDocument.Parse(File.ReadAllText(AnswerFile));
        var a = answer.RootElement;
        if (!a.TryGetProperty("press", out var press) || press.GetString() == (string?)_push?["Press"]) return "None";
        if (a.GetProperty("id").GetString() != (string?)_push?["Id"]) return "ForEarlier";
        if (_killed || _why is not null) return "TooLate";
        return a.GetProperty("choice").GetString() switch { "now" => "Now", "delay" => "Delay", "wait" => "Wait", var other => other ?? "" };
    }

    private string NoticeFile => Path.Combine(_dir, UpdateNotice.NoticeFileName);
    private string AnswerFile => Path.Combine(_dir, UpdateNotice.AnswerFileName);
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The push looks until it goes ahead, and must do that when <paramref name="after"/> is over and for this reason. No earlier step of a scenario takes time.</summary>
    private Reply GoesAhead(TimeSpan after, string why)
    {
        var from = Now;
        while (_why is null && Now - from <= after)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            Look();
        }
        return _why == why && Now - from == after ? Reply.Done() : Reply.Fault($"the push said '{_why}' after {Now - from}, not '{why}' after {after}");
    }

    private void Look()
    {
        _why = (string?)Call("Step-UpdateNotice", _push!, Now, ScriptBlock.Create("$true"));
        if (_why is not null) Call("Stop-UpdateNotice", _push!);
    }

    private static object? Call(string function, params object[] args)
    {
        using var ps = Pwsh.Create(s_runspace.Value);
        ps.AddCommand(function);
        foreach (var a in args) ps.AddArgument(a);
        var said = ps.Invoke();
        return said.Count == 0 ? null : said[^1]?.BaseObject;
    }

    private static Runspace OpenRunspace()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "BeagleTerm.sln"))) root = root.Parent;
        var script = Path.Combine(root?.FullName ?? throw new InvalidOperationException("no BeagleTerm.sln above the driver"), "scripts", "push-windows-apply.ps1");
        var all = Parser.ParseFile(script, out _, out var errors).FindAll(a => a is FunctionDefinitionAst, searchNestedScriptBlocks: false)
            .Cast<FunctionDefinitionAst>().ToDictionary(f => f.Name);
        if (errors.Length > 0) throw new InvalidOperationException($"{script}: {errors[0].Message}");
        var runspace = RunspaceFactory.CreateRunspace(InitialSessionState.CreateDefault());
        runspace.Open();
        using var ps = Pwsh.Create(runspace);
        ps.AddScript(string.Join("\n", Functions.Select(f => all[f].Extent.Text))).Invoke();
        return runspace;
    }
}
