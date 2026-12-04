using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>One <c>*.kdl</c> file of a config directory, as read.</summary>
internal sealed record ProjectConfigFile(string Name, string Text, int Bytes);

/// <summary>
/// A config directory read whole (<c>&lt;repo&gt;/.beagleterm</c>, or the user's): its files in ordinal
/// name order, their hash, and what could not be read. Reading never throws.
/// </summary>
internal sealed record ProjectConfigFiles(
    string Directory,
    bool Exists,
    IReadOnlyList<ProjectConfigFile> Files,
    string? Hash,
    IReadOnlyList<ProjectConfigError> Errors)
{
    /// <summary>Most files a config directory may hold; past it the directory is refused whole.</summary>
    internal const int MaxFiles = 32;
    /// <summary>Largest one file may be.</summary>
    internal const int MaxFileBytes = 64 * 1024;
    internal const string DirectoryName = ".beagleterm";
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);

    public static ProjectConfigFiles None(string directory) => new(directory, false, [], null, []);

    /// <summary>
    /// What the files' names and sizes and times are now, cheap enough to ask on every lookup: a cache
    /// compares it to decide whether to read again. Null when the directory does not exist.
    /// </summary>
    public static string? Fingerprint(string directory)
    {
        try
        {
            var dir = new DirectoryInfo(directory);
            if (!dir.Exists) return null;
            var sb = new StringBuilder();
            foreach (var f in dir.EnumerateFiles("*.kdl", SearchOption.TopDirectoryOnly).OrderBy(f => f.Name, StringComparer.Ordinal).Take(MaxFiles + 1))
                sb.Append(f.Name).Append('\0').Append(f.Length).Append('\0').Append(f.LastWriteTimeUtc.Ticks).Append('\n');
            return sb.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "unreadable:" + ex.GetType().Name;
        }
    }

    /// <summary>
    /// Reads every <c>*.kdl</c> directly in <paramref name="directory"/> (not recursive; a symbolic link to
    /// a file outside it is not followed — the bytes trusted must be the bytes in the repository). The hash
    /// is SHA-256 over each file's name and bytes in name order, so any byte changed, any file added,
    /// removed or renamed is a different hash.
    /// </summary>
    public static ProjectConfigFiles Read(string directory)
    {
        var errors = new List<ProjectConfigError>();
        List<FileInfo> infos;
        try
        {
            var dir = new DirectoryInfo(directory);
            if (!dir.Exists) return None(directory);
            infos = dir.EnumerateFiles("*.kdl", SearchOption.TopDirectoryOnly).OrderBy(f => f.Name, StringComparer.Ordinal).Take(MaxFiles + 1).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(directory, true, [], null, [new(null, null, $"the directory could not be read ({ex.GetType().Name})")]);
        }
        if (infos.Count > MaxFiles)
            return new(directory, true, [], null, [new(null, null, $"more than {MaxFiles} .kdl files; none is read")]);

        var files = new List<ProjectConfigFile>();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var info in infos)
        {
            if (info.LinkTarget is not null)
            {
                errors.Add(new(info.Name, null, "is a symbolic link; config files must be regular files in the directory"));
                continue;
            }
            if (info.Length > MaxFileBytes)
            {
                errors.Add(new(info.Name, null, $"is {info.Length} bytes; the limit is {MaxFileBytes}"));
                continue;
            }
            byte[] bytes;
            try
            {
                // Bounded: a FIFO named *.kdl has length 0 and an open that blocks until a writer comes.
                var read = Task.Run(() => File.ReadAllBytes(info.FullName));
                if (!read.Wait(ReadTimeout))
                {
                    errors.Add(new(info.Name, null, "could not be read in time (not a regular file?)"));
                    continue;
                }
                bytes = read.Result;
            }
            catch (AggregateException ax) when (ax.InnerException is IOException or UnauthorizedAccessException)
            {
                errors.Add(new(info.Name, null, $"could not be read ({ax.InnerException.GetType().Name})"));
                continue;
            }
            if (bytes.Length > MaxFileBytes)
            {
                errors.Add(new(info.Name, null, $"is {bytes.Length} bytes; the limit is {MaxFileBytes}"));
                continue;
            }
            string text;
            try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
            catch (DecoderFallbackException)
            {
                errors.Add(new(info.Name, null, "is not UTF-8 text"));
                continue;
            }
            sha.AppendData(Encoding.UTF8.GetBytes(info.Name));
            sha.AppendData([0]);
            sha.AppendData(BitConverter.GetBytes((long)bytes.Length));
            sha.AppendData(bytes);
            files.Add(new ProjectConfigFile(info.Name, text.TrimStart('﻿'), bytes.Length));
        }
        // A file that could not be read is part of what the user would be trusting: it changes the hash too.
        foreach (var e in errors) { sha.AppendData(Encoding.UTF8.GetBytes("!" + e.File + "\0" + e.Message)); }
        var hash = files.Count == 0 && errors.Count == 0 ? null : Convert.ToHexStringLower(sha.GetHashAndReset());
        return new(directory, true, files, hash, errors);
    }
}
