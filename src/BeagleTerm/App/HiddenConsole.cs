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

            if (!AllocConsole())
                return;

            var hwnd = GetConsoleWindow();
            if (hwnd != IntPtr.Zero)
                ShowWindow(hwnd, SW_HIDE);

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
    /// Puts back a standard handle that <see cref="AllocConsole"/> overwrote. A zero handle means
    /// the process genuinely had none (a shell-launched GUI has no stdout), and in that case the
    /// console's own handle is the better answer — so leave it alone.
    /// </summary>
    private static void RestoreStdHandle(int which, IntPtr original)
    {
        if (original != IntPtr.Zero)
            SetStdHandle(which, original);
    }
}
