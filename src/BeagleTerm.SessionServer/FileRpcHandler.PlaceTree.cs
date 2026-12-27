using System.Formats.Tar;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>file.placeTree {path, size?, uploadId?, sessionManagerId?}</c>: unpacks an upload, a plain tar of what the user dropped, into the
/// folder <c>path</c>. A page can read a dropped folder but never learns its path, so nothing but its content can be sent.
/// <para>
/// The archive is not trusted. It is read twice: first every entry is judged, and one that is not a plain file or folder, that would
/// leave the folder, that this disk can't name, that stands for two things, or that would go through a link or onto something that is
/// no file refuses the whole archive before anything is written. Each path is judged again right before it is written: the folder may
/// be shared.
/// </para>
/// <para>
/// Without <c>uploadId</c> nothing is written, as for <c>file.place</c>. A file that is there is replaced in one step and keeps its
/// permissions. The archive's owners and permissions are not used. Giving the upload up ends the work: the files that are whole by
/// then stay. Asked again, it goes on after the last entry it placed: an earlier file may have been edited since.
/// </para>
/// </summary>
internal sealed partial class FileRpcHandler
{
    // Public (allowlisted) messages.
    internal const string NoFolderMessage = "That folder is not on this host";
    internal const string BadArchiveMessage = "What arrived is not a set of files and folders";
    internal const string OtherFolderMessage = "Those files are already going into another folder";

    internal const string TooManyMessage = "Those are too many files and folders for one drop";
    internal const string StoppedMessage = "The files could not all be written";

    private const int MaxLabelChars = 120;

    /// <summary>What a name in an archive may take to say: a path is at most 4 KB, and .NET allocates what the archive announces.</summary>
    private const int MaxNameHeaderBytes = 64 * 1024;

    private const int TarBlock = 512;

    /// <summary>Every name is remembered while an archive is judged: this many take some 200 MB.</summary>
    internal static int MaxNames { get; set; } = 1_000_000;

    private static readonly int MaxPathBytes = OperatingSystem.IsMacOS() ? 980 : 4000;

    private readonly record struct TreeEntry(string Relative, string Full, bool IsFolder);

    private async Task HandleFilePlaceTree(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        if (request.GetStringParam("path") is not { Length: > 0 } path)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Missing 'path' parameter", cancellationToken);
            return;
        }
        long needed = 0;
        StagedUpload? upload = null;
        // Said with every refusal: the user has to know that it was not nothing.
        string Placed() => upload?.Tree.Files is > 0 and var n ? $" ({n} of the files {(n == 1 ? "is" : "are")} in place)" : "";
        try
        {
            var root = Path.TrimEndingDirectorySeparator(ResolvePlace(request, path));
            if (!Directory.Exists(root)) throw new PlaceRefusedException(File.Exists(root) ? NotAFolderMessage : NoFolderMessage, "not-a-folder");
            if (request.GetStringParam("uploadId") is not { Length: > 0 } uploadId)
            {
                needed = Math.Max(0, GetLongParam(request, "size") ?? 0);
                var any = Path.Combine(root, "any");
                EnsureWritable(any);
                EnsureRoom(any, needed, twice: true);
                await client.WriteResponseAsync(request.Id, new { path = root }, cancellationToken);
                return;
            }
            upload = Staged(uploadId);
            needed = upload.Bytes;
            await upload.Unpacking.WaitAsync(cancellationToken);
            try
            {
                Staged(uploadId);
                if (upload.PlacedAt is { } other && other != root) throw new PlaceRefusedException(OtherFolderMessage, "bad-path");
                await UnpackAsync(uploadId, upload, root, cancellationToken);
            }
            finally
            {
                upload.Unpacking.Release();
            }
            await client.WriteResponseAsync(request.Id, new { path = root, files = upload.Tree.Files, bytes = upload.Tree.Bytes }, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or EndOfStreamException)
        {
            RpcErrorScrub.LogFault("file.placeTree", ex);
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, BadArchiveMessage, new { code = "bad-archive" }, cancellationToken);
        }
        catch (IOException ex) when (upload is not null && !DiskRoom.IsDiskFull(ex))
        {
            RpcErrorScrub.LogFault("file.placeTree", ex);
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, StoppedMessage + Placed(), new { code = "stopped" }, cancellationToken);
        }
        catch (Exception ex)
        {
            await WritePlaceErrorAsync(client, request, "file.placeTree", ex, needed, cancellationToken, Placed());
        }
    }

    private async Task UnpackAsync(string uploadId, StagedUpload upload, string root, CancellationToken cancellationToken)
    {
        await using var archive = OpenStaged(upload);
        var (entries, left) = await JudgeAsync(uploadId, archive, root, upload.Tree.Entries, cancellationToken);
        if (entries == upload.Tree.Entries) return;
        EnsureRoom(Path.Combine(root, "any"), left);

        upload.PlacedAt = root;
        archive.Position = 0;
        var buffer = new byte[PlaceBufferBytes];
        await using var reader = new TarReader(archive, leaveOpen: true);
        for (var index = 0; await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry; index++)
        {
            if (index < upload.Tree.Entries) continue;
            Staged(uploadId);
            var item = Judge(entry, root);
            if (item.IsFolder)
            {
                Directory.CreateDirectory(item.Full);
                upload.Tree = upload.Tree with { Entries = index + 1 };
                continue;
            }
            using (await FileWriteLocks.AcquireAsync(item.Full, cancellationToken))
            {
                // Looked at again: another write may have been waited for.
                item = Judge(entry, root);
                if (Path.GetDirectoryName(item.Full) is { } folder) Directory.CreateDirectory(folder);
                await AtomicFile.WriteAsync(item.Full,
                    (target, ct) => CopyWhileWantedAsync(uploadId, entry.DataStream ?? Stream.Null, target, entry.Length, buffer, ct),
                    _ => { Staged(uploadId); EnsureNoLink(root, item); return Task.CompletedTask; },
                    cancellationToken, flushToDisk: File.Exists(item.Full), followLinks: false);
                SetTime(item.Full, entry.ModificationTime);
                upload.Tree = new(index + 1, upload.Tree.Files + 1, upload.Tree.Bytes + entry.Length);
            }
        }
    }

    /// <summary>Judges the whole archive and writes nothing. Answers how many entries it has, and the bytes from <paramref name="from"/> on.</summary>
    private async Task<(int Entries, long Left)> JudgeAsync(string uploadId, FileStream archive, string root, int from, CancellationToken cancellationToken)
    {
        await EnsurePlainTarAsync(archive, cancellationToken);
        archive.Position = 0;
        var fold = FoldsNames(root);
        // One node for each name, under its folder's: a path of a thousand folders costs a thousand short names, not their sum.
        var names = new Dictionary<(int Folder, string Name), (int Id, bool IsFolder)>();
        var entries = 0;
        long left = 0;
        await using var reader = new TarReader(archive, leaveOpen: true);
        for (; await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry; entries++)
        {
            Staged(uploadId);
            var item = Judge(entry, root);
            var parts = item.Relative.Split('/');
            var folder = 0;
            for (var i = 0; i < parts.Length; i++)
            {
                var isLast = i == parts.Length - 1;
                var key = (folder, fold ? parts[i].Normalize(System.Text.NormalizationForm.FormC).ToUpperInvariant() : parts[i]);
                if (names.TryGetValue(key, out var known))
                {
                    if (!known.IsFolder || (isLast && !item.IsFolder)) throw TwiceNamed(string.Join('/', parts[..(i + 1)]));
                }
                else
                {
                    if (names.Count >= MaxNames) throw new PlaceRefusedException(TooManyMessage, "too-many");
                    names[key] = known = (names.Count + 1, !isLast || item.IsFolder);
                }
                folder = known.Id;
            }
            if (entries >= from) left = checked(left + entry.Length);
        }
        return (entries, left);
    }

    /// <summary>
    /// Walks the headers alone and refuses an archive of anything but files, folders and short names for them. <see cref="TarReader"/>
    /// takes as much memory as a header announces before it reads a byte of it.
    /// </summary>
    private static async Task EnsurePlainTarAsync(FileStream archive, CancellationToken cancellationToken)
    {
        var block = new byte[TarBlock];
        long? told = null;
        var isTold = false;
        while (true)
        {
            if (await archive.ReadAtLeastAsync(block, TarBlock, throwOnEndOfStream: false, cancellationToken) < TarBlock) throw new InvalidDataException("no end");
            if (block.AsSpan().IndexOfAnyExcept((byte)0) < 0) return;
            var size = Octal(block.AsSpan(124, 12));
            // A reader may take a header without a sum for the end, and what follows would be missing.
            var sum = 8L * ' ';
            for (var i = 0; i < TarBlock; i++) if (i is < 148 or >= 156) sum += block[i];
            if (Octal(block.AsSpan(148, 8)) != sum) throw new InvalidDataException("a damaged header");
            var type = block[156];
            if (type == 'x')
            {
                if (size > MaxNameHeaderBytes || isTold) throw new InvalidDataException("a header too long, or two of them");
                var records = new byte[size];
                await archive.ReadExactlyAsync(records, cancellationToken);
                told = SizeIn(records);
                isTold = true;
            }
            else if (type is (byte)'0' or 0 or (byte)'5')
            {
                size = told ?? size;
                if (type == '5' && size != 0) throw new InvalidDataException("a folder with bytes");
                (told, isTold) = (null, false);
                if (size > archive.Length - archive.Position) throw new InvalidDataException("cut off");
                archive.Seek(size, SeekOrigin.Current);
            }
            else throw new InvalidDataException("neither a file nor a folder");
            archive.Seek((TarBlock - size % TarBlock) % TarBlock, SeekOrigin.Current);
        }
    }

    /// <summary>A number in a header. Stricter than <see cref="TarReader"/>, which ends it at the first NUL: digits after one are refused.</summary>
    private static long Octal(ReadOnlySpan<byte> field)
    {
        long number = 0;
        foreach (var digit in field.TrimEnd(" \0"u8).TrimStart((byte)' '))
            number = digit is >= (byte)'0' and <= (byte)'7' ? number * 8 + (digit - '0') : throw new InvalidDataException("no number");
        return number;
    }

    /// <summary>
    /// The size a pax header gives the next entry, if it gives one. A record's length and its line break have to agree:
    /// <see cref="TarReader"/> goes by the line break, and the two have to find the same headers.
    /// </summary>
    private static long? SizeIn(ReadOnlySpan<byte> records)
    {
        long? size = null;
        while (records.Length > 0)
        {
            var space = records.IndexOf((byte)' ');
            if (space <= 0 || !TryNumber(records[..space], out var length) || length <= space + 1 || length > records.Length || records[(int)length - 1] != '\n')
                throw new InvalidDataException("no record");
            var record = records[(space + 1)..((int)length - 1)];
            if (record.Contains((byte)'\n')) throw new InvalidDataException("a line break in a record");
            if (record.StartsWith("size="u8))
            {
                if (size is not null || !TryNumber(record[5..], out var told)) throw new InvalidDataException("no size");
                size = told;
            }
            records = records[(int)length..];
        }
        return size;
    }

    private static bool TryNumber(ReadOnlySpan<byte> digits, out long number)
        => long.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number);

    /// <summary>
    /// Whether the folder's disk takes "a" and "A" for one name. Asked of the disk: a Linux host can have a Windows disk mounted. Makes and
    /// removes an empty file.
    /// </summary>
    private static bool FoldsNames(string root)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) return true;
        var probe = $".{Guid.NewGuid():N}.tmp";
        using (new FileStream(Path.Combine(root, probe), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose))
            return File.Exists(Path.Combine(root, probe.ToUpperInvariant()));
    }

    /// <summary>Where an entry goes, or a refusal. Looks at the disk and changes nothing.</summary>
    private static TreeEntry Judge(TarEntry entry, string root)
    {
        var isFolder = entry.EntryType is TarEntryType.Directory;
        if (entry.Name.Length > MaxPathBytes) throw TooLong(entry.Name);
        if (!isFolder && entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            throw new PlaceRefusedException(BadArchiveMessage, "bad-archive");
        switch (TarEntryPath.Classify(entry.Name, OperatingSystem.IsWindows(), out var relative))
        {
            case TarEntryPath.Verdict.Ok: break;
            case TarEntryPath.Verdict.Unrepresentable: throw new PlaceRefusedException($"{BadNameMessage}: {Label(relative)}", "bad-name");
            default: throw new PlaceRefusedException(BadArchiveMessage, "bad-archive");
        }
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        // The system's own reading of the name has to be the name.
        if (full != prefix + relative.Replace('/', Path.DirectorySeparatorChar)) throw new PlaceRefusedException($"{BadNameMessage}: {Label(relative)}", "bad-name");
        // Found only by the write otherwise, with half of the files in place.
        var bytes = System.Text.Encoding.UTF8;
        if (relative.Split('/').Any(part => (OperatingSystem.IsWindows() ? part.Length : bytes.GetByteCount(part)) > 255)
            || bytes.GetByteCount(full) > MaxPathBytes) throw TooLong(relative);
        var item = new TreeEntry(relative, full, isFolder);
        EnsureNoLink(root, item);
        if (isFolder ? !Directory.Exists(full) && HostFileClassifier.Classify(full) != HostFileKind.Missing : HostFileClassifier.Classify(full) == HostFileKind.Other)
            throw InTheWay(relative);
        return item;
    }

    /// <summary>Nothing between the folder and the entry, nor the entry's own place, may be a link: it could lead anywhere.</summary>
    private static void EnsureNoLink(string root, TreeEntry item)
    {
        var parts = item.Relative.Split('/');
        var current = root;
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
            var there = string.Join('/', parts[..(i + 1)]);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new PlaceRefusedException($"\"{Label(there)}\" is a link on this host, and nothing is written through it", "link");
            if (i < parts.Length - 1 && (attributes & FileAttributes.Directory) == 0) throw InTheWay(there);
        }
    }

    private static PlaceRefusedException InTheWay(string relative)
        => new($"Something else has the name \"{Label(relative)}\" on this host", "in-the-way");

    private static PlaceRefusedException TooLong(string relative)
        => new($"This name is too long for this host: {Label(relative)}", "bad-name");

    private static PlaceRefusedException TwiceNamed(string relative)
        => new($"Two of these have the same name on this host: {Label(relative)}", "same-name");

    /// <summary>A name to show: one line, not endless.</summary>
    private static string Label(string name)
    {
        var line = string.Concat(name.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '?' : c));
        return line.Length <= MaxLabelChars ? line : "…" + line[^MaxLabelChars..];
    }

    private static void SetTime(string path, DateTimeOffset modified)
    {
        if (modified.ToUnixTimeSeconds() <= 0) return;
        try { File.SetLastWriteTimeUtc(path, modified.UtcDateTime); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { }
    }
}
