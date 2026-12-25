using System.Diagnostics;
using System.Text;
using BeagleTerm.Acp;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Capabilities.Start;

/// <summary>
/// The registry as the sources read it. <see cref="SubKeys"/> is null when the key is not there; anything else that goes
/// wrong throws, because "could not read it" is not "it is not there".
/// </summary>
internal interface IStartRegistry
{
    IReadOnlyList<string>? SubKeys(string path);
    string? Value(string path, string name);
}

/// <summary>
/// Where the sources read: the one seam between them and this computer. Nothing here runs a program, asks WSL, contacts a
/// host or starts a shell; each member is a file, a registry key or a list of folders.
/// </summary>
internal sealed record StartComputer(
    Func<IReadOnlyList<string>> PathFolders,
    string SshConfigPath,
    IStartRegistry? Registry,
    Func<string, string?> FileVersion)
{
    public static StartComputer This { get; } = new(
        () => [.. AgentExecutableResolver.SplitPath(CurrentPath()).Distinct(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)],
        TransportConfig.DefaultSshConfigPath(),
        OperatingSystem.IsWindows() ? new WindowsStartRegistry() : null,
        VersionOf);

    /// <summary>
    /// This process's PATH, then what a program installed since would be found by: on Windows the User and Machine PATH in the
    /// registry, elsewhere what the user's shell reported if the daemon has already asked it. The shell is not asked here.
    /// </summary>
    private static string CurrentPath() => string.Join(Path.PathSeparator, new[]
    {
        Environment.GetEnvironmentVariable("PATH"),
        OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) : UserShellEnvironment.Current?.Path,
        OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) : null,
    }.Where(p => !string.IsNullOrEmpty(p)));

    /// <summary>The product version a file states about itself, without the build part; null when it states none.</summary>
    private static string? VersionOf(string file)
    {
        var said = FileVersionInfo.GetVersionInfo(file).ProductVersion;
        return string.IsNullOrWhiteSpace(said) ? null : said.Split('+', ' ')[0];
    }
}

internal static class StartPlaces
{
    /// <summary>The sources in the order the list has them. WSL is a place to look in only where there is a registry.</summary>
    public static IReadOnlyList<IStartSource> Of(StartComputer computer) =>
    [
        new PowerShellSource(computer),
        .. computer.Registry is { } registry ? [new WslSource(registry)] : Array.Empty<IStartSource>(),
        new SshSource(computer.SshConfigPath),
        new AgentSource(computer),
    ];

    /// <summary>This computer's sources; in an E2E instance, those of the folder the test names (<see cref="StartE2e"/>).</summary>
    public static IReadOnlyList<IStartSource> OfThisComputer() =>
        StartE2e.FolderFor(Environment.GetEnvironmentVariable, BeagleTermPaths.IsDefaultInstance) is { } folder
            ? StartE2e.Sources(folder)
            : Of(StartComputer.This);
}

/// <summary>PowerShell 7 and later from the installer's registry keys and from PATH, then Windows PowerShell.</summary>
internal sealed class PowerShellSource(StartComputer computer) : IStartSource
{
    internal const string InstalledKey = @"HKLM\SOFTWARE\Microsoft\PowerShellCore\InstalledVersions";
    internal const string WindowsPowerShellKey = @"HKLM\SOFTWARE\Microsoft\PowerShell\3\PowerShellEngine";

    public string Id => StartSources.PowerShell;

    public StartReading Read()
    {
        var entries = new List<StartEntry>();
        var onPath = AgentExecutableResolver.FindOnPath("pwsh", computer.PathFolders());
        var onPathVersion = onPath is null ? null : VersionOfPwsh(onPath);
        if (onPath is not null) entries.Add(Entry("pwsh", onPathVersion, "pwsh"));

        // Installed side by side with the one PATH finds (a preview, an older one): started in a terminal of its own (<c>/x</c>) by its path.
        foreach (var key in computer.Registry?.SubKeys(InstalledKey) ?? [])
        {
            var version = computer.Registry!.Value($@"{InstalledKey}\{key}", "SemanticVersion");
            if (string.IsNullOrWhiteSpace(version) || version == onPathVersion) continue;
            var folder = computer.Registry.Value($@"{InstalledKey}\{key}", "InstallLocation") ?? computer.Registry.Value($@"{InstalledKey}\{key}", "InstallDir");
            var file = string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(folder, "pwsh.exe");
            if (file is null || file.Contains('\'') || !File.Exists(file)) continue;
            entries.Add(Entry($"pwsh:{version}", version, $"/x '{file}'"));
        }

        if (computer.Registry?.Value(WindowsPowerShellKey, "PowerShellVersion") is { Length: > 0 } windows)
            entries.Add(new StartEntry($"{Id}:windows", Id, "Windows PowerShell", ShortVersion(windows), Command: "powershell"));
        return new(entries);
    }

    private StartEntry Entry(string id, string? version, string command) =>
        new($"{Id}:{id}", Id, "PowerShell", version, Command: command);

    /// <summary>The version pwsh.dll states, beside the program PATH leads to (a link is followed).</summary>
    private string? VersionOfPwsh(string program)
    {
        try
        {
            var target = File.ResolveLinkTarget(program, returnFinalTarget: true)?.FullName ?? program;
            var dll = Path.Combine(Path.GetDirectoryName(target) ?? "", "pwsh.dll");
            return File.Exists(dll) ? computer.FileVersion(dll) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } // the program is there; only its version is not known
    }

    /// <summary><c>5.1.22621.4391</c> is known as 5.1.</summary>
    private static string ShortVersion(string version) => Version.TryParse(version, out var v) ? $"{v.Major}.{v.Minor}" : version;
}

/// <summary>WSL distros from the registry, where WSL lists them. WSL itself is not asked: that would start it.</summary>
internal sealed class WslSource(IStartRegistry registry) : IStartSource
{
    internal const string DistrosKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Lxss";
    internal const string NotInstalled = "not-installed";

    /// <summary>An installed distro's <c>State</c>; the others are being installed, removed or converted.</summary>
    private const string InstalledState = "1";

    /// <summary>Docker Desktop's own, which are not for working in.</summary>
    private static readonly HashSet<string> NotForPeople = new(StringComparer.OrdinalIgnoreCase) { "docker-desktop", "docker-desktop-data" };

    public string Id => StartSources.Wsl;

    public StartReading Read()
    {
        if (registry.SubKeys(DistrosKey) is not { Count: > 0 } keys) return new([], NotInstalled);
        var first = registry.Value(DistrosKey, "DefaultDistribution");
        var names = new List<string>();
        foreach (var key in keys.OrderBy(k => !string.Equals(k, first, StringComparison.OrdinalIgnoreCase)).ThenBy(k => k, StringComparer.Ordinal))
        {
            // WSL keeps other things under this key too; a distro is what has a name.
            if (registry.Value($@"{DistrosKey}\{key}", "DistributionName") is not { Length: > 0 } name) continue;
            if (registry.Value($@"{DistrosKey}\{key}", "State") is { } state && state != InstalledState) continue;
            if (!NotForPeople.Contains(name) && !names.Contains(name)) names.Add(name);
        }
        return new([.. names.Select(n => new StartEntry($"{Id}:{n}", Id, n, Uri: $"wsl://{n}"))]);
    }
}

/// <summary>The hosts <c>~/.ssh/config</c> names, in its order. No host is contacted.</summary>
internal sealed class SshSource(string configPath) : IStartSource
{
    /// <summary>The most read in one look: the config and the files it includes, each time one is included.</summary>
    internal const int MaxConfigBytes = 1024 * 1024;

    public string Id => StartSources.Ssh;

    public StartReading Read()
    {
        var left = MaxConfigBytes;
        string[] lines;
        try { lines = Lines(configPath); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new([]); }
        var hosts = SshConfigReader.ListHosts(lines, Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? ".", Lines);
        return new([.. hosts.Select(h => new StartEntry($"{Id}:{h.Alias}", Id, h.Alias,
            Address: h.Config.HostName is { Length: > 0 } name && !string.Equals(name, h.Alias, StringComparison.OrdinalIgnoreCase) ? name : null,
            Uri: $"workspace://{h.Alias}"))]);

        // Opened once, and never read past the limit: a size asked for first may no longer be true when the file is read.
        string[] Lines(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new MemoryStream();
            var chunk = new byte[8192];
            while (file.Read(chunk, 0, Math.Min(chunk.Length, left + 1)) is > 0 and var read)
            {
                if ((left -= read) < 0) throw new InvalidDataException("the SSH config is too large to read here");
                bytes.Write(chunk, 0, read);
            }
            bytes.Position = 0;
            using var text = new StreamReader(bytes);
            var said = new List<string>();
            while (text.ReadLine() is { } line) said.Add(line);
            return [.. said];
        }
    }
}

/// <summary>The agent CLIs on PATH, by the names the rest of the app gives them. None is run.</summary>
internal sealed class AgentSource(StartComputer computer) : IStartSource
{
    public string Id => StartSources.Agents;

    public StartReading Read()
    {
        var folders = computer.PathFolders();
        return new([.. TerminalNaming.AgentCommands.Where(c => AgentExecutableResolver.FindOnPath(c, folders) is not null)
            .Select(c => new StartEntry($"{Id}:{c}", Id, TerminalNaming.AgentName(c), Command: c))]);
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class WindowsStartRegistry : IStartRegistry
{
    public IReadOnlyList<string>? SubKeys(string path)
    {
        using var key = Open(path);
        return key?.GetSubKeyNames();
    }

    public string? Value(string path, string name)
    {
        using var key = Open(path);
        return Convert.ToString(key?.GetValue(name), System.Globalization.CultureInfo.InvariantCulture) is { Length: > 0 } value ? value : null;
    }

    private static Microsoft.Win32.RegistryKey? Open(string path)
    {
        var cut = path.IndexOf('\\');
        var hive = path[..cut] == "HKLM" ? Microsoft.Win32.RegistryHive.LocalMachine : Microsoft.Win32.RegistryHive.CurrentUser;
        using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, Microsoft.Win32.RegistryView.Registry64);
        return root.OpenSubKey(path[(cut + 1)..]);
    }
}
