namespace BeagleTerm.Utilities;

/// <summary>
/// Locates embedded session-server binaries for remote deployment.
/// Used by WorkspaceConnection (SSH) and WslConnection to find the bundled server.
/// </summary>
public static class ServerDeployment
{
    /// <summary>
    /// Finds the embedded session-server directory for the given runtime identifier.
    /// Looks for <c>{AppDir}/session-server/{rid}/BeagleTerm.SessionServer</c>
    /// (self-contained) or <c>{AppDir}/session-server/{rid}-fd/</c> (framework-dependent).
    /// </summary>
    /// <param name="rid">Target runtime identifier (e.g. "linux-x64", "linux-arm64").</param>
    /// <param name="frameworkDependent">
    /// When true, looks for the smaller framework-dependent build variant ({rid}-fd).
    /// The caller must confirm the remote host has a compatible .NET runtime before using this.
    /// </param>
    /// <returns>The directory path if found, or null.</returns>
    public static string? FindEmbeddedServerDir(string rid, bool frameworkDependent = false)
    {
        var dirName = frameworkDependent ? $"{rid}-fd" : rid;
        var candidate = Path.Combine(AppContext.BaseDirectory, "session-server", dirName);

        if (Directory.Exists(candidate) &&
            File.Exists(Path.Combine(candidate, "BeagleTerm.SessionServer")))
        {
            return candidate;
        }

        return null;
    }

    /// <summary>
    /// Finds the pre-built tar.gz for the given runtime identifier.
    /// Created by build.sh at <c>{AppDir}/session-server/{rid}[-fd].tar.gz</c>.
    /// Returns null if the file doesn't exist (e.g. dev mode without a full build).
    /// </summary>
    public static string? FindEmbeddedServerTar(string rid, bool frameworkDependent = false)
    {
        var name = frameworkDependent ? $"{rid}-fd" : rid;
        var candidate = Path.Combine(AppContext.BaseDirectory, "session-server", $"{name}.tar.gz");
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// Reads the pre-computed SHA256 hash for the given runtime identifier.
    /// Created by build.sh at <c>{AppDir}/session-server/{rid}[-fd].hash</c>.
    /// Returns null if the file doesn't exist (e.g. dev mode without a full build).
    /// </summary>
    public static string? ReadEmbeddedVersionHash(string rid, bool frameworkDependent = false)
    {
        var name = frameworkDependent ? $"{rid}-fd" : rid;
        var candidate = Path.Combine(AppContext.BaseDirectory, "session-server", $"{name}.hash");
        if (!File.Exists(candidate)) return null;
        return File.ReadAllText(candidate).Trim();
    }

    /// <summary>
    /// Returns true if the dotnet version string indicates a runtime compatible with
    /// the session server (major version >= 10).
    /// Accepts "10.0.0", "10.0.100+build", etc. Returns false for "MISSING" or unparseable output.
    /// </summary>
    public static bool IsDotNetCompatible(string versionOutput)
    {
        if (string.IsNullOrWhiteSpace(versionOutput) || versionOutput.Trim() == "MISSING")
            return false;
        var clean = versionOutput.Trim().Split(['+', '-', ' '])[0];
        return Version.TryParse(clean, out var v) && v.Major >= 10;
    }

    /// <summary>
    /// Dev mode fallback: creates a .tar.gz of a directory when no pre-built tar exists.
    /// </summary>
    public static async Task CreateTarGzAsync(string sourceDir, string outputPath, CancellationToken ct)
    {
        using var process = new System.Diagnostics.Process();
        process.StartInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "tar",
            ArgumentList = { "czf", outputPath, "-C", sourceDir, "." },
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        process.Start();
        await process.WaitForExitAsync(ct);

        if (process.ExitCode != 0)
        {
            var stderr = await process.StandardError.ReadToEndAsync(ct);
            throw new InvalidOperationException(
                $"Failed to create deploy tarball: {stderr}");
        }
    }

    /// <summary>
    /// Computes a version hash at runtime when no pre-built .hash file exists.
    /// </summary>
    public static string? ComputeHashFallback(string rid, bool fd)
    {
        var dir = FindEmbeddedServerDir(rid, fd);
        if (dir is null) return null;
        var dll = Path.Combine(dir, "BeagleTerm.SessionServer.dll");
        return File.Exists(dll) ? ServerVersionHash.Compute(dll) : null;
    }
}
