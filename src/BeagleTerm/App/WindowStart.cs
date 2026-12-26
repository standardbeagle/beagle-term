using BeagleTerm.Utilities;

namespace BeagleTerm.App;

/// <summary>Who opened this window.</summary>
public enum StartedBy { User, SignIn, WindowsRestart }

/// <summary>
/// One window where Windows would open two. After an update restart it reopens the app (<see cref="WindowsRestart"/>), and the
/// sign-in entry (<see cref="SignInStart"/>) starts it as well, in either order or at the same moment. The sign-in start ends
/// quietly when any window runs or is starting, and a reopened one when the sign-in start came first. A window the user opens
/// is never refused, and as many are reopened as were open. The steps and their order: tests/Statewalk/models/checked/window-start.kdl.
/// </summary>
/// <remarks>
/// Two named objects, in this session and for this instance, that live as long as the process holds them. They are never
/// locked: that they exist is what they say, and Windows tells who made one.
/// </remarks>
internal sealed class WindowStart : IDisposable
{
    internal const string AtSignIn = "--at-sign-in";
    internal const string AfterRestart = "--after-restart";

    private readonly List<Mutex> _held = [];

    private WindowStart() { }

    public static StartedBy By(string[] args) =>
        args.Contains(AtSignIn) ? StartedBy.SignIn : args.Contains(AfterRestart) ? StartedBy.WindowsRestart : StartedBy.User;

    /// <summary>The arguments of a start the user asks for himself ("Try again"), made from this process's own.</summary>
    public static IEnumerable<string> AsUser(IEnumerable<string> args) => args.Where(a => a is not (AtSignIn or AfterRestart));

    /// <summary>To hold until this window has gone. Null: another window is there or coming, so this start ends without one.</summary>
    public static WindowStart? Enter(StartedBy by) => Enter(by, BeagleTermPaths.InstanceName);

    internal static WindowStart? Enter(StartedBy by, string instance)
    {
        var window = $"Local\\BeagleTerm.{instance}.Window";
        var signIn = window + ".SignIn";
        var start = new WindowStart();
        // First the sign-in mark, then the window: a reopened window that finds the window finds the mark too.
        if (by == StartedBy.SignIn) start.Hold(signIn);
        var first = start.Hold(window);
        if (first || by == StartedBy.User) return start;
        if (by == StartedBy.WindowsRestart && !Exists(signIn)) return start;
        start.Dispose();
        DiagnosticLog.Log($"[WindowStart] {by}: BeagleTerm is open or opening already; ending without a window");
        return null;
    }

    /// <summary>True when nobody held it before. One that can't be opened (an elevated window's) is there. Other failures refuse no window.</summary>
    private bool Hold(string name)
    {
        try
        {
            _held.Add(new Mutex(false, name, out var created));
            return created;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (Exception ex) when (ex is IOException or WaitHandleCannotBeOpenedException)
        {
            DiagnosticLog.Log($"[WindowStart] could not say that a window is open: {ex.GetType().Name}");
            return true;
        }
    }

    private static bool Exists(string name)
    {
        try
        {
            if (!Mutex.TryOpenExisting(name, out var mark)) return false;
            mark.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
        catch (IOException) { return false; }
    }

    public void Dispose()
    {
        foreach (var held in _held) held.Dispose();
        _held.Clear();
    }
}
