using System.Text;
using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>files:saveLocal {text, name}</c>: "Save to this computer" for an editor's buffer with its unsaved edits, UTF-8 as it is
/// on screen. It lands in this computer's Downloads folder (<see cref="DefaultSaveDirectory"/>, the folder a browser download
/// would use), under its own name made unique, and the reply says where. A file on a terminal's host is saved by
/// <c>transfer:download</c> with <c>saveToDownloads</c>, which streams it.
///
/// <para>
/// The write is staged: a hidden <c>.part</c> file beside the target, then a rename; any failure removes the part file, so a
/// failed save leaves nothing behind. The destination is never taken from the request — a client names what to save, never
/// where on this computer it goes. A paired phone cannot reach this at all: it is not on any device scope
/// (<c>DeviceGate</c> denies by default), and a phone saves through its own browser.
/// </para>
/// </summary>
internal sealed partial class FileTransferHandler
{
    /// <summary>Where a saved file goes: the user's Downloads folder.</summary>
    internal static string DefaultSaveDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    internal const string NoSpaceMessage = "There is not enough free space in the Downloads folder.";
    internal const string WriteFailedMessage = "The file could not be saved to this computer.";
    private const int MaxSaveNameChars = 200;

    private async Task HandleSaveLocalAsync(JsonElement payload)
    {
        var (_, scope) = Begin("files:saveLocal", payload);
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("text", out var t) || t.ValueKind != JsonValueKind.String)
        {
            scope.Error("Missing 'text'", "bad-request");
            return;
        }
        var bytes = Encoding.UTF8.GetBytes(t.GetString()!);
        var name = SafeFileName(Str(payload, "name", MaxNameChars) ?? "untitled.txt");

        string dir;
        try
        {
            dir = _saveDirectory();
            Directory.CreateDirectory(dir);
            if (FreeBytes(dir) is { } free && free < bytes.LongLength + 1024 * 1024)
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

        var part = Transfers.LocalFileSaver.PartPath(dir, name);
        var keep = false;
        try
        {
            await using (var stream = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await stream.WriteAsync(bytes);
            var target = await Transfers.LocalFileSaver.MoveToFreeNameAsync(part, dir, name, CancellationToken.None, SaveSteps);
            DiagnosticLog.Log($"[FileTransferHandler] saved {bytes.LongLength} bytes to {target}");
            scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["savedTo"] = target,
                ["name"] = Path.GetFileName(target),
                ["bytes"] = bytes.LongLength,
            });
        }
        catch (Transfers.FileDownloadException ex) when (ex.Reason == Transfers.FileDownloadFailure.Kept)
        {
            keep = true;
            scope.Error(ex.Message, ex.Code);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[FileTransferHandler] save failed: {ex.GetType().Name}: {ex.Message}");
            scope.Error(WriteFailedMessage, "write-failed");
        }
        finally
        {
            if (!keep) await Transfers.FinishedDownload.DiscardAsync(() => File.Delete(part));
        }
    }

    /// <summary>Tests force a refused rename here.</summary>
    internal Transfers.FinishedDownload.Steps? SaveSteps { get; init; }

    private static long? FreeBytes(string dir)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace; }
        catch { return null; }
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
}
