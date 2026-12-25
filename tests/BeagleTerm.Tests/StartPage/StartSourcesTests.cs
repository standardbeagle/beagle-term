using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.Start;
using Xunit;

namespace BeagleTerm.Tests.StartPage;

/// <summary>
/// What each source of the start page makes of the files and registry keys it reads (docs/features/start-page.md). Everything is
/// read from a folder this test writes; when a source is read, and what a slow or failing one does, is
/// tests/Statewalk/models/start-found.kdl.
/// </summary>
public sealed class StartSourcesTests : IDisposable
{
    private readonly string _dir = TestTemp.CreateSubdirectory("start-sources-").FullName;
    private readonly string _bin;

    public StartSourcesTests() => _bin = Directory.CreateDirectory(Path.Combine(_dir, "bin")).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class Registry(Dictionary<string, Dictionary<string, string>> keys) : IStartRegistry
    {
        public IReadOnlyList<string>? SubKeys(string path)
        {
            var under = keys.Keys.Where(k => k.StartsWith(path + '\\', StringComparison.Ordinal)).Select(k => k[(path.Length + 1)..]).ToList();
            return under.Count > 0 || keys.ContainsKey(path) ? under : null;
        }
        public string? Value(string path, string name) => keys.TryGetValue(path, out var v) && v.TryGetValue(name, out var value) ? value : null;
    }

    private StartComputer Computer(Dictionary<string, Dictionary<string, string>>? registry = null) => new(
        () => [_bin], Path.Combine(_dir, "ssh_config"), registry is null ? null : new Registry(registry), f => File.ReadAllText(f).Trim());

    private void Program(string folder, string name)
    {
        var file = Path.Combine(folder, OperatingSystem.IsWindows() ? name + ".exe" : name);
        File.WriteAllText(file, "never run");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static Dictionary<string, string> Distro(string name, string state = "1") => new() { ["DistributionName"] = name, ["State"] = state };

    [Fact]
    public void Wsl_ListsInstalledDistros_TheDefaultFirst_WithoutDockerDesktops()
    {
        const string key = WslSource.DistrosKey;
        var reading = new WslSource(new Registry(new()
        {
            [key] = new() { ["DefaultDistribution"] = "{c}" },
            [key + @"\{a}"] = Distro("Debian"),
            [key + @"\{b}"] = Distro("docker-desktop"),
            [key + @"\{c}"] = Distro("Ubuntu-24.04"),
            [key + @"\{d}"] = Distro("docker-desktop-data"),
            [key + @"\{e}"] = Distro("half-installed", state: "3"),
            [key + @"\AppxInstallerCache"] = new() { ["Other"] = "1" },
        })).Read();

        Assert.Equal(["Ubuntu-24.04", "Debian"], reading.Entries.Select(e => e.Name));
        Assert.Equal("wsl://Ubuntu-24.04", reading.Entries[0].Uri);
        Assert.All(reading.Entries, e => Assert.Null(e.Command));
        Assert.Null(reading.Reason);
    }

    [Fact]
    public void Wsl_WithoutItsKey_IsNotInstalled_ButOnlyDockersDistros_IsJustNothing()
    {
        Assert.Equal(WslSource.NotInstalled, new WslSource(new Registry([])).Read().Reason);
        var docker = new WslSource(new Registry(new() { [WslSource.DistrosKey + @"\{b}"] = Distro("docker-desktop") })).Read();
        Assert.Empty(docker.Entries);
        Assert.Null(docker.Reason);
    }

    [Fact]
    public void Ssh_ListsTheConfigsHosts_InFileOrder_WithTheAddressWhereItSaysMore()
    {
        File.WriteAllText(Path.Combine(_dir, "ssh_config"), """
            Host zeta
              HostName 192.0.2.7
            Host alpha
              HostName alpha
            Host *.example
              User nobody
            Host *
              ServerAliveInterval 30
            """);
        var entries = new SshSource(Path.Combine(_dir, "ssh_config")).Read().Entries;
        Assert.Equal([("zeta", "192.0.2.7"), ("alpha", null)], entries.Select(e => (e.Name, e.Address)));
        Assert.Equal("workspace://zeta", entries[0].Uri);
    }

    [Fact]
    public void Ssh_WithoutAConfig_HasNothing_AndOneTooLarge_IsAFailure()
    {
        Assert.Empty(new SshSource(Path.Combine(_dir, "none")).Read().Entries);
        Assert.Empty(new SshSource(Path.Combine(_dir, "no-folder", "none")).Read().Entries);
        var large = Path.Combine(_dir, "large");
        File.WriteAllBytes(large, new byte[SshSource.MaxConfigBytes + 1]);
        Assert.Throws<InvalidDataException>(() => new SshSource(large).Read());
    }

    /// <summary>Only a config that is not there means there is none: a folder in its place cannot be opened as a file.</summary>
    [Fact]
    public void Ssh_AConfigThatCannotBeRead_IsAFailure() =>
        Assert.ThrowsAny<Exception>(() => new SshSource(_bin).Read());

    [Fact]
    public void Ssh_ReadsWhatTheConfigIncludes_UpToTheSameLimit()
    {
        var config = Path.Combine(_dir, "ssh_config");
        File.WriteAllText(config, "Include more\nHost last\n");
        File.WriteAllText(Path.Combine(_dir, "more"), "Host included\n");
        Assert.Equal(["included", "last"], new SshSource(config).Read().Entries.Select(e => e.Name));

        // One that includes itself twice doubles at each of sixteen levels; the limit ends it.
        File.WriteAllText(Path.Combine(_dir, "more"), "Include more\nInclude more\n#" + new string('x', 1000) + "\n");
        Assert.Throws<InvalidDataException>(() => new SshSource(config).Read());
    }

    [Fact]
    public void Agents_AreTheOnesOnPath_AndNoneIsRun()
    {
        Assert.Empty(new AgentSource(Computer()).Read().Entries);
        Program(_bin, "claude");
        Program(_bin, "codex");
        Program(_bin, "acp"); // a protocol, not a program people start
        var entries = new AgentSource(Computer()).Read().Entries;
        Assert.Equal(["claude", "codex"], entries.Select(e => e.Command!).Order());
        Assert.All(entries, e => Assert.Null(e.Uri));
    }

    [Fact]
    public void PowerShell_IsTheOneOnPath_ThenOthersInstalledBesideIt_ThenWindowsPowerShell()
    {
        Program(_bin, "pwsh");
        File.WriteAllText(Path.Combine(_bin, "pwsh.dll"), "7.5.4");
        var preview = Directory.CreateDirectory(Path.Combine(_dir, "7-preview")).FullName;
        File.WriteAllText(Path.Combine(preview, "pwsh.exe"), "never run");
        const string key = PowerShellSource.InstalledKey;
        var entries = new PowerShellSource(Computer(new()
        {
            [key + @"\{same}"] = new() { ["SemanticVersion"] = "7.5.4", ["InstallLocation"] = _bin },
            [key + @"\{preview}"] = new() { ["SemanticVersion"] = "7.6.0-preview.4", ["InstallLocation"] = preview },
            [key + @"\{gone}"] = new() { ["SemanticVersion"] = "7.2.0", ["InstallLocation"] = Path.Combine(_dir, "gone") },
            [PowerShellSource.WindowsPowerShellKey] = new() { ["PowerShellVersion"] = "5.1.22621.4391" },
        })).Read().Entries;

        Assert.Equal([("PowerShell", "7.5.4"), ("PowerShell", "7.6.0-preview.4"), ("Windows PowerShell", "5.1")], entries.Select(e => (e.Name, e.Version!)));
        Assert.Equal(["pwsh", $"/x '{Path.Combine(preview, "pwsh.exe")}'", "powershell"], entries.Select(e => e.Command!));
    }

    [Fact]
    public void WhereThereIsNoRegistry_WslIsNotAPlaceToLook()
    {
        Assert.Equal([StartSources.PowerShell, StartSources.Ssh, StartSources.Agents], StartPlaces.Of(Computer()).Select(s => s.Id));
        Assert.Equal([StartSources.PowerShell, StartSources.Wsl, StartSources.Ssh, StartSources.Agents], StartPlaces.Of(Computer([])).Select(s => s.Id));
    }

    [Theory]
    [InlineData("/x", false, "/x")]
    [InlineData("/x", true, null)]
    [InlineData("", false, null)]
    [InlineData(null, false, null)]
    public void TheTestFolder_IsNeverReadByTheInstalledApp(string? set, bool isDefaultInstance, string? folder) =>
        Assert.Equal(folder, StartE2e.FolderFor(_ => set, isDefaultInstance));
}
