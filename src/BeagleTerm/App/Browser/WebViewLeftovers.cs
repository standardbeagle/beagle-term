namespace BeagleTerm.App.Browser;

/// <summary>
/// Empties the web view's HTTP cache once, before the web view starts: nothing a browser panel shows is kept
/// in it any more, and what an earlier version kept is of no use. Only the cache's own folders go; what pages store, the
/// window's settings among it, stays.
/// </summary>
internal static class WebViewLeftovers
{
    internal const string MarkerName = "webview-cache-cleared";
    private const string SetAside = ".cleared-";

    /// <param name="caches">The cache's folders (<see cref="Utilities.BeagleTermPaths.WebViewHttpCaches"/>).</param>
    /// <returns>The deleting, which the start does not wait for. The folders are out of the web view's way at once.</returns>
    public static Task ClearHttpCacheOnce(IReadOnlyList<string> caches, Action<string> log)
    {
        // Beside the cache, because instances that share one are to empty it once together.
        static string MarkerFor(string cache) => Path.Combine(Path.GetDirectoryName(cache)!, MarkerName);
        caches = [.. caches.Where(c => !File.Exists(MarkerFor(c)))];
        if (caches.Count == 0) return Task.CompletedTask;
        try
        {
            foreach (var cache in caches.Where(Directory.Exists)) Directory.Move(cache, cache + SetAside + Guid.NewGuid().ToString("N"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another window of this instance has it open (Windows). The next start tries again.
            log($"[WebViewLeftovers] the web view's cache is in use and stays for now: {ex.GetType().Name}");
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            try
            {
                foreach (var cache in caches)
                {
                    var parent = Path.GetDirectoryName(cache)!;
                    Directory.CreateDirectory(parent);
                    foreach (var old in Directory.EnumerateDirectories(parent, Path.GetFileName(cache) + SetAside + "*")) Directory.Delete(old, recursive: true);
                }
                foreach (var marker in caches.Select(MarkerFor).Distinct()) File.WriteAllText(marker, "");
                log("[WebViewLeftovers] emptied the web view's cache");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"[WebViewLeftovers] could not delete all of the web view's old cache: {ex.GetType().Name}");
            }
        });
    }
}
