using System.Text;
using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>files:saveLocal</c>: "Save to this computer" from the desktop window — a file on a terminal's host (the viewer's
/// and editor's Download, a path's link menu), or an editor's buffer with its unsaved edits. The file lands in this
/// computer's Downloads folder (<see cref="DefaultSaveDirectory"/>, the folder a browser download would use), under its
/// own name made unique, and the reply says where.
///
/// <list type="bullet">
/// <item><c>{path, processId?, sessionManagerId?}</c>: the host's file, read through the same capped, sliced
/// <c>file.serve</c> (and, for a printed path, <c>process.resolvePath</c>) as <c>files:download</c>. Anything over
/// <see cref="MaxSaveBytes"/> is refused before a byte is written.</item>
/// <item><c>{text, name}</c>: the text given, UTF-8, under the same cap — an editor's buffer as it is on screen.</item>
/// </list>
///
/// <para>
/// The write is staged: bytes go to a hidden <c>.part</c> file beside the target, are checked against the length the
/// host reported, and only then renamed into place; any failure removes the part file, so a failed save leaves
/// nothing behind. The folder's free space is checked first. The destination is never taken from the request — a
/// client names what to save, never where on this computer it goes. A paired phone cannot reach this at all: it is
/// not on any device scope (<c>DeviceGate</c> denies by default), and a phone saves through its own browser.
/// </para>
/// </summary>
internal sealed partial class FileTransferHandler
{
    /// <summary>Where a saved file goes: the user's Downloads folder.</summary>
    internal static string DefaultSaveDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>The most one save writes: the daemon's <c>FileRpcHandler.MaxFileBytes</c> (a test holds them equal).</summary>
    internal const long MaxSaveBytes = 50L * 1024 * 1024;

    internal const string NoSpaceMessage = "There is not enough free space in the Downloads folder.";
    internal const string WriteFailedMessage = "The file could not be saved to this computer.";
    private const int MaxSaveNameChars = 200;

    private async Task HandleSaveLocalAsync(JsonElement payload)
    {
        var (sm, scope) = Begin("files:saveLocal", payload);
        var text = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString() : null;
        var path = Str(payload, "path", MaxPathChars);
        if (text is null && path is null)
        {
            scope.Error("Missing 'path' or 'text'", "bad-request");
            return;
        }

        if (text is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.LongLength > MaxSaveBytes)
            {
                scope.Error(TooLarge(), "too-large");
                return;
            }
            var name = SafeFileName(Str(payload, "name", MaxNameChars) ?? "untitled.txt");
            await SaveAsync(scope, name, bytes.LongLength, async (stream, _) =>
            {
                await stream.WriteAsync(bytes);
                return bytes.LongLength;
            });
            return;
        }

        // A path a terminal printed means what its host says it means, as for files:download.
        if (Str(payload, "processId", MaxIdChars) is { } processId)
        {
            var resolved = await _pipeline.SendAsync(sm, "process.resolvePath",
                new Dictionary<string, object?> { ["path"] = path, ["processId"] = processId }, scope);
            if (Refused(resolved, scope, "process.resolvePath")) return;
            if (!resolved.TryGetResult(out var r) || StrOf(r, "path") is not { } absolute)
            {
                scope.Error(BridgeRefusals.NoResult("process.resolvePath"));
                return;
            }
            if (!(r.TryGetProperty("exists", out var e) && e.ValueKind == JsonValueKind.True))
            {
                scope.Error($"File not found: {path}", "not-found");
                return;
            }
            path = absolute;
        }

        // The first slice says how long the file is, so the cap and the free space are checked before writing.
        var first = await ReadSliceAsync(sm, path!, 0, scope);
        if (first is null) return;
        if (first.Value.Total > MaxSaveBytes)
        {
            scope.Error(TooLarge(), "too-large");
            return;
        }
        var fileName = SafeFileName(path!.Replace('\\', '/').TrimEnd('/').Split('/').LastOrDefault() ?? "download");
        await SaveAsync(scope, fileName, first.Value.Total, async (stream, _) =>
        {
            var slice = first.Value;
            long written = 0;
            for (;;)
            {
                await stream.WriteAsync(slice.Bytes);
                written += slice.Bytes.Length;
                if (written >= slice.Total || slice.Bytes.Length == 0) return written;
                if (await ReadSliceAsync(sm, path!, written, scope) is not { } next) return -1;
                slice = next;
            }
        }, sourcePath: path);
    }

    private readonly record struct Slice(byte[] Bytes, long Total);

    /// <summary>One capped <c>file.serve</c> slice; null when it was refused (the scope has been answered).</summary>
    private async Task<Slice?> ReadSliceAsync(string? sm, string path, long offset, ReplyScope scope)
    {
        var reply = await _pipeline.SendAsync(sm, "file.serve", new Dictionary<string, object?>
        {
            ["path"] = path, ["offset"] = offset, ["length"] = DownloadSliceBytes, ["capped"] = true,
        }, scope);
        if (Refused(reply, scope, "file.serve")) return null;
        if (!reply.TryGetResult(out var result) || StrOf(result, "content") is not { } content)
        {
            scope.Error(BridgeRefusals.NoResult("file.serve"));
            return null;
        }
        byte[] bytes;
        try { bytes = Convert.FromBase64String(content); }
        catch (FormatException)
        {
            scope.Error(BridgeRefusals.NoResult("file.serve"));
            return null;
        }
        var total = result.TryGetProperty("totalSize", out var tot) && tot.TryGetInt64(out var n) ? n : bytes.LongLength;
        return new Slice(bytes, total);
    }

    /// <summary>
    /// Stages <paramref name="write"/>'s bytes in a part file, checks the length, renames it to a free name, and
    /// answers. <paramref name="write"/> returns the bytes written, or -1 when it has already answered a refusal.
    /// </summary>
    private async Task SaveAsync(ReplyScope scope, string name, long expected, Func<Stream, CancellationToken, Task<long>> write,
        string? sourcePath = null)
    {
        string dir;
        try
        {
            dir = _saveDirectory();
            Directory.CreateDirectory(dir);
            if (FreeBytes(dir) is { } free && free < expected + 1024 * 1024)
            {
                scope.Error(NoSpaceMessage, "no-space");
                return;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[FileTransferHandler] save folder unavailable: {ex.GetType().Name}: {ex.Message}");
            scope.Error(WriteFailedMessage, "write-failed");
            return;
        }

        var part = Path.Combine(dir, $".{name}.{Guid.NewGuid():N}.part");
        try
        {
            long written;
            await using (var stream = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                written = await write(stream, CancellationToken.None);
                if (written < 0) return;
                await stream.FlushAsync();
            }
            if (written != expected)
            {
                // The file changed under the read: what was saved is not the file anyone asked for.
                scope.Error("The file changed while it was being saved. Try again.", "changed");
                return;
            }
            var target = FreeName(dir, name);
            File.Move(part, target);
            DiagnosticLog.Log($"[FileTransferHandler] saved {written} bytes to {target}");
            scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["savedTo"] = target,
                ["name"] = Path.GetFileName(target),
                ["bytes"] = written,
                ["path"] = sourcePath,
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[FileTransferHandler] save failed: {ex.GetType().Name}: {ex.Message}");
            scope.Error(WriteFailedMessage, "write-failed");
        }
        finally
        {
            try { if (File.Exists(part)) File.Delete(part); }
            catch (Exception ex) { DiagnosticLog.Log($"[FileTransferHandler] could not remove {part}: {ex.GetType().Name}"); }
        }
    }

    private static long? FreeBytes(string dir)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace; }
        catch { return null; }
    }

    /// <summary><c>name</c>, or <c>name (2).ext</c>, <c>name (3).ext</c>… — the first that does not exist yet.</summary>
    internal static string FreeName(string dir, string name)
    {
        var candidate = Path.Combine(dir, name);
        if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 2; i < 10_000; i++)
        {
            candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{stem} ({Guid.NewGuid():N}){ext}");
    }

    /// <summary>A file name that is only a name on every platform: no folders, no reserved characters, never empty.</summary>
    internal static string SafeFileName(string raw)
    {
        var last = raw.Replace('\\', '/').Split('/').LastOrDefault(s => s.Length > 0) ?? "";
        var sb = new StringBuilder(last.Length);
        foreach (var c in last)
            sb.Append(c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c);
        var name = sb.ToString().Trim().TrimEnd('.', ' ');
        if (name is "" or "." or "..") name = "download";
        // Windows reserves these device names whatever the extension.
        var stem = Path.GetFileNameWithoutExtension(name).ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])))
            name = "_" + name;
        return name.Length > MaxSaveNameChars ? name[..MaxSaveNameChars] : name;
    }

    private static string TooLarge() =>
        $"It is larger than {MaxSaveBytes / (1024 * 1024)} MB, the most that can be saved this way.";
}
