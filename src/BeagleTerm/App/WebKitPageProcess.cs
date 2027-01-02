using System.Runtime.InteropServices;

namespace BeagleTerm.App;

/// <summary>
/// WebKitGTK's process that draws the window's page. Left to end by itself it goes through <c>exit()</c>, where the graphics
/// driver frees its data while WebKit's GPU painting threads are still ending, and now and then it crashes there
/// (https://bugs.webkit.org/show_bug.cgi?id=303336): a core dump, and on some desktops a crash report, for a window that
/// closed in order. Ended by WebKit itself (SIGKILL) it never gets there.
/// </summary>
internal static class WebKitPageProcess
{
    // The versions Photino.Native is linked to, so they are loaded already.
    private const string Gtk = "libgtk-3.so.0", WebKit = "libwebkit2gtk-4.1.so.0", GObject = "libgobject-2.0.so.0", GLib = "libglib-2.0.so.0";

    /// <summary>
    /// Ends the page's process of every window of this app. On the UI thread, and only once nothing of the page is wanted any
    /// more. A failure is logged and no more: the window closes either way.
    /// </summary>
    public static void End()
    {
        try
        {
            var windows = gtk_window_list_toplevels();
            try
            {
                var webView = webkit_web_view_get_type();
                var ended = 0;
                for (var at = windows; at != 0; at = Marshal.ReadIntPtr(at, nint.Size)) // GList: data, next
                {
                    // Photino puts the web view straight into its window.
                    var window = Marshal.ReadIntPtr(at);
                    if (g_type_check_instance_is_a(window, gtk_bin_get_type()) == 0) continue;
                    var child = gtk_bin_get_child(window);
                    if (child == 0 || g_type_check_instance_is_a(child, webView) == 0) continue;
                    webkit_web_view_terminate_web_process(child);
                    ended++;
                }
                DiagnosticLog.Log($"[AppHost] page processes ended: {ended}");
            }
            finally { g_list_free(windows); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            DiagnosticLog.Log($"[AppHost] could not end the page's process: {ex.Message}");
        }
    }

    [DllImport(Gtk)] private static extern nint gtk_window_list_toplevels();
    [DllImport(Gtk)] private static extern nint gtk_bin_get_child(nint bin);
    [DllImport(Gtk)] private static extern nuint gtk_bin_get_type();
    [DllImport(GObject)] private static extern int g_type_check_instance_is_a(nint instance, nuint type);
    [DllImport(GLib)] private static extern void g_list_free(nint list);
    [DllImport(WebKit)] private static extern nuint webkit_web_view_get_type();
    [DllImport(WebKit)] private static extern void webkit_web_view_terminate_web_process(nint webView);
}
