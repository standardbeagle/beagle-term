using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace BeagleTerm.App;

/// <summary>
/// Claims this GUI process's Windows console up front, hidden, so that nothing can later allocate
/// a <em>visible</em> one.
///
/// <para>
/// The symptom this removes is a console window that flashed on screen mid-startup — measured at
/// 895x518 on a 1536x864 display, visible for 38ms, ~17s after launch, as a separate top-level
/// window from the app's own. Not the WebView repainting: a real <c>ConsoleWindowClass</c> window
/// owned by <c>BeagleTerm.exe</c>.
/// </para>
///
/// <para>
/// Cause: creating a local PTY allocates a classic console host in-process. Both processes that
/// spawn PTYs show it — a <c>conhost.exe 0x4</c> appears alongside the pseudoconsole's own
/// <c>conhost.exe --headless --width .. --height .. --signal .. --server ..</c>. The session
/// daemon has the same allocation and never flashes, because <c>LocalSessionBridge</c> starts it
/// with <c>CreateNoWindow = true</c> and a console allocated under <c>CREATE_NO_WINDOW</c> is born
/// hidden. The GUI is launched by Explorer with no such flag, so the identical allocation produces
/// a window that is born visible and only hidden afterwards.
/// </para>
///
/// <para>
/// So the fix is to make the allocation happen on our terms instead of preventing it: take the
/// console before the UI exists and hide it immediately. A process has at most one console, so the
/// later PTY-driven allocation finds one already present and creates no window at all. Doing this
/// at the top of <c>Main</c> — before Photino, before the WebView, before any message pump — keeps
/// the hide adjacent to the allocation.
/// </para>
///
/// <para>
/// Adjacent was not enough: <c>AllocConsole</c> creates the window with the show state the process
/// was launched with, so from Explorer or the Start menu it is drawn before <c>SW_HIDE</c> lands.
/// The flash moved from ~17s to launch instead of going away (measured: <c>IsWindowVisible</c> true
/// straight after <c>AllocConsole</c> under a normal or minimized launch, false under a hidden one).
/// <c>AllocConsoleWithOptions(ALLOC_CONSOLE_MODE_NO_WINDOW)</c>, Windows 11 24H2+, creates a console
/// that has no window at all, exactly what <c>CREATE_NO_WINDOW</c> gives the daemon; older builds
/// keep the allocate-then-hide fallback.
/// </para>
///
/// <para>
/// Windows-only by nature. Elsewhere this is a no-op: there is no console to allocate, and the
/// pty is a real device.
/// </para>
/// </summary>
internal static class HiddenConsole
{
    private const int SW_HIDE = 0;
    private const int STD_INPUT_HANDLE = -10;
    private const int STD_OUTPUT_HANDLE = -11;
    private const int STD_ERROR_HANDLE = -12;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    private const int ALLOC_CONSOLE_MODE_NO_WINDOW = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct AllocConsoleOptions
    {
        public int Mode;
        public int UseShowWindow; // BOOL
        public ushort ShowWindow;
    }

    /// <summary>Windows 11 24H2+ (build 26100). Absent on older builds: EntryPointNotFoundException.</summary>
    [DllImport("kernel32.dll")]
    private static extern int AllocConsoleWithOptions(ref AllocConsoleOptions options, out int result);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);

    /// <summary>
    /// Allocates this process's console and hides its window. Safe to call more than once, and
    /// safe to call when a console already exists (an inherited one from a terminal launch, or a
    /// dev-tree <c>dotnet run</c>) — in that case nothing is allocated and nothing is hidden,
    /// because that console belongs to whoever launched us and is not ours to take away.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void ClaimHidden()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // An existing console was inherited from the launching terminal. Hiding it would hide the
        // user's own window, and there is nothing to pre-empt: the later allocation is skipped
        // anyway because the process already has a console.
        if (GetConsoleWindow() != IntPtr.Zero)
            return;

        try
        {
            // AllocConsole REPLACES the process's standard handles with the new console's, which
            // would silently sever any redirection our launcher set up — the dev backend runs
            // under a supervisor that captures stdout, and losing it makes a healthy process look
            // like a dead one. Capture the handles first and put them back afterwards: we want the
            // console, not its stdio.
            var stdIn = GetStdHandle(STD_INPUT_HANDLE);
            var stdOut = GetStdHandle(STD_OUTPUT_HANDLE);
            var stdErr = GetStdHandle(STD_ERROR_HANDLE);

            if (!AllocateWindowless())
            {
                // AllocConsole creates the window SHOWN — with the show state Explorer launched us
                // with — and only then can it be hidden, so it is drawn for a few milliseconds:
                // the flash at every launch. The fallback for builds before 24H2 only.
                if (!AllocConsole())
                    return;

                var hwnd = GetConsoleWindow();
                if (hwnd != IntPtr.Zero)
                    ShowWindow(hwnd, SW_HIDE);
            }

            RestoreStdHandle(STD_INPUT_HANDLE, stdIn);
            RestoreStdHandle(STD_OUTPUT_HANDLE, stdOut);
            RestoreStdHandle(STD_ERROR_HANDLE, stdErr);
        }
        catch (DllNotFoundException)
        {
            // Best effort: a missing console API means no console will be allocated later either.
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    /// <summary>
    /// A console with no window at all, the same kind a child started with CREATE_NO_WINDOW gets.
    /// False when the API is not on this build or refuses.
    /// </summary>
    private static bool AllocateWindowless()
    {
        try
        {
            var options = new AllocConsoleOptions { Mode = ALLOC_CONSOLE_MODE_NO_WINDOW };
            return AllocConsoleWithOptions(ref options, out _) >= 0;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Puts back a standard handle exactly as it was before <see cref="AllocConsole"/> overwrote it
    /// — INCLUDING a zero one. A zero handle means the process genuinely had none: an Explorer or
    /// Start-menu launch of a GUI has no stdout, and .NET then gives <c>Console.Out</c> and
    /// <c>Console.Error</c> a null stream, so every write is free.
    ///
    /// <para>
    /// This used to leave the console's own handle in place for that case, as "the better answer".
    /// It is the worst one: the console is hidden, so nobody can read what is written to it, and
    /// each write is a synchronous round trip to its <c>conhost.exe</c>. Photino logged every web
    /// message there from the UI thread (see <see cref="PhotinoLogging"/>), and the installed app's
    /// hidden conhost burned 307 CPU-seconds in 46 hours doing it — three times the session
    /// daemon. Under memory pressure a write that waits on a paged-out conhost blocks its caller,
    /// which on the UI thread is a window marked "Not Responding".
    /// </para>
    ///
    /// <para>
    /// Zero is also what the process had before this class existed, when its PTYs already worked:
    /// a ConPTY child is attached to its pseudoconsole, not to our standard handles (the session
    /// daemon spawns the same children with redirected pipes as ITS standard handles).
    /// </para>
    /// </summary>
    private static void RestoreStdHandle(int which, IntPtr original) => SetStdHandle(which, original);
}
