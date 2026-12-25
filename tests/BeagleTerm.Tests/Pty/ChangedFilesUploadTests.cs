using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// An update that sends only the changed files (<see cref="ChangedFilesUpload"/>), with its scripts RUN in a real
/// <c>sh</c> against a temp <c>$HOME</c>: what is staged is the payload to the byte, and whatever goes wrong on the way
/// leaves the install as it was. The orders are the <c>changed-files-upload</c> model's.
/// </summary>
public sealed class ChangedFilesUploadTests : IDisposable
{
    private const string Token = "tok";
    private const string FakeServer = "#!/bin/sh\necho 'beagle-session-server 9.9.9'\n";
    private static readonly RemoteHostLayout Layout = RemoteHostLayout.For(null);
    private static readonly string Library = string.Concat(Enumerable.Range(0, 20_000).Select(i => $"library line {i * 7919}\n"));

    private readonly ShortSocketDir _tmp = ShortSocketDir.Create("changed");
    private string Home => Path.Combine(_tmp.Path, "h");
    private string Payload => Path.Combine(_tmp.Path, "payload");
    private string FullTar => Path.Combine(_tmp.Path, "full.tar.gz");
    private string Install => Path.Combine(Home, ".beagle-term");
    private string Staged => Path.Combine(Home, Layout.StagingDirName(Token));
    private string Upload => Path.Combine(Home, Layout.UploadFileName(Token));

    public ChangedFilesUploadTests() => Directory.CreateDirectory(Home);
    public void Dispose() => _tmp.Dispose();

    /// <summary>The new version: one library as installed, one in another place, new code, and one tool three times.</summary>
    private static Dictionary<string, string> NewVersion() => new()
    {
        ["BeagleTerm.SessionServer"] = FakeServer,
        ["BeagleTerm.SessionServer.dll"] = "new code",
        ["Library.dll"] = Library,
        ["runtimes/unix/lib/Moved.dll"] = "moved " + Library,
        ["bctl"] = "new tool",
        ["program-ask"] = "new tool",
        ["tmux-shim/tmux"] = "new tool",
        ["beaglectl"] = "same tool",
        ["empty.json"] = "",
    };

    private static Dictionary<string, string> OldInstall() => new()
    {
        ["workspace-server"] = FakeServer,
        ["BeagleTerm.SessionServer.dll"] = "old code",
        ["Library.dll"] = Library,
        ["Moved.dll"] = "moved " + Library,
        ["bctl"] = "old tool",
        ["beaglectl"] = "same tool", // written without its execute bit
        ["Gone.dll"] = "not in the new version",
        [".version"] = "old-hash",
        ["server.log"] = "keep me",
    };

    [SkippableFact]
    public async Task AnUpdate_SendsOnlyWhatTheHostLacks_AndStagesThePayloadToTheByte()
    {
        var hash = await PrepareAsync();

        var built = await BuildAsync(hash);

        // The new code, the tool once for its three places, and the empty file. "Moved.dll" is at a path the
        // payload does not have, so the host was not asked about it and it is sent.
        Assert.NotNull(built);
        Assert.Equal(4, built.Sent);
        Assert.Equal(3, built.Kept);
        var report = Stage(hash);
        Assert.True(report.Staged, report.FailedDetail);
        AssertStagedIsThePayload(hash);
        AssertInstallUntouched();
    }

    [SkippableFact]
    public async Task ToolsStayExecutable_WhetherSentOrKept()
    {
        var hash = await PrepareAsync();
        Assert.NotNull(await BuildAsync(hash));
        Assert.True(Stage(hash).Staged);
        if (OperatingSystem.IsWindows()) return;

        foreach (var tool in new[] { "workspace-server", "bctl", "beaglectl", "program-ask", "tmux-shim/tmux" })
            Assert.True((File.GetUnixFileMode(Path.Combine(Staged, tool)) & UnixFileMode.UserExecute) != 0, tool);
    }

    /// <summary>The model's <c>assembleMixture</c>: the proof refuses it, and the whole archive still installs.</summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileThatChangedAfterItWasHashed_IsRefused_AndTheWholeArchiveFollows(bool removed)
    {
        var hash = await PrepareAsync();
        Assert.NotNull(await BuildAsync(hash));
        var library = Path.Combine(Install, "Library.dll");
        if (removed) File.Delete(library);
        else await File.WriteAllTextAsync(library, "somebody wrote here");

        var report = Stage(hash);

        Assert.Equal(ChangedFilesUpload.FailedStage, report.FailedStage);
        Assert.False(report.Staged);
        AssertNoLeftovers();
        Assert.Equal("old code", await File.ReadAllTextAsync(Path.Combine(Install, "BeagleTerm.SessionServer.dll")));

        File.Copy(FullTar, Upload);
        var whole = Stage(hash, changedOnly: false);
        Assert.True(whole.Staged, whole.FailedDetail);
        AssertStagedIsThePayload(hash);
    }

    /// <summary>The model's <c>cut</c>: however much of the archive arrived, nothing is staged and the install stays.</summary>
    [SkippableTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(50)]
    [InlineData(99)]
    public async Task AnArchiveCutShort_StagesNothing(int percent)
    {
        var hash = await PrepareAsync();
        Assert.NotNull(await BuildAsync(hash));
        var bytes = await File.ReadAllBytesAsync(Upload);
        await File.WriteAllBytesAsync(Upload, bytes[..(bytes.Length * percent / 100)]);

        var report = Stage(hash);

        Assert.True(report.Failed);
        Assert.False(report.Staged);
        AssertNoLeftovers();
        AssertInstallUntouched();
    }

    [SkippableFact]
    public async Task AHostWithoutAnInstall_OrAPayloadThatIsNotTheNamedVersion_GetsTheWholeArchive()
    {
        var hash = await PrepareAsync();
        Assert.Null(await ChangedFilesUpload.BuildAsync(FullTar, hash, new Dictionary<string, string>(), Upload, default));
        Assert.Null(await BuildAsync(new string('0', 64)));
        Directory.Delete(Install, recursive: true);
        Assert.Empty(ChangedFilesUpload.ParseInventory(Inventory()));
    }

    [Theory]
    [InlineData("BEAGLE_DEPLOY=STAGED", false)]
    [InlineData("BEAGLE_DEPLOY_FAILED=changed the files do not add up to the version", true)]
    [InlineData("BEAGLE_DEPLOY_FAILED=extract unexpected end of file", true)]
    [InlineData("BEAGLE_DEPLOY_FAILED=space need_kb=2 free_kb=1 path=/home/u", true)]
    [InlineData("", true)] // no report
    [InlineData("BEAGLE_DEPLOY_FAILED=verify the staged server did not run (exit 1)", false)] // proven files: all of them would not run either
    public void TheWholeArchiveFollows_WheneverNothingWasStaged(string output, bool follows) =>
        Assert.Equal(follows, ChangedFilesUpload.NeedsWholeArchive(StagedDeploy.Parse(output)));

    [Fact]
    public void AnInventory_TakesOnlyHashesAndPlainPaths()
    {
        var hash = new string('a', 64);
        var have = ChangedFilesUpload.ParseInventory(string.Join('\n',
            $"BEAGLE_HAVE={hash}  ok/Library.dll\r", $"BEAGLE_HAVE={new string('b', 64)}  ../outside", $"BEAGLE_HAVE={new string('c', 64)}  $(id)",
            "BEAGLE_HAVE=short  x", $"{new string('d', 64)}  no-marker", $"BEAGLE_HAVE={new string('E', 64)}  upper"));
        Assert.Equal(new KeyValuePair<string, string>(hash, "ok/Library.dll"), Assert.Single(have));
        Assert.Null(ChangedFilesUpload.InventoryScript(Layout, ["a b.dll"]));
        Assert.Null(ChangedFilesUpload.InventoryScript(Layout, ["-rf"]));
    }

    // ---- fixtures ----------------------------------------------------------------------------

    private async Task<string> PrepareAsync()
    {
        Skip.If(Sh is null, "no POSIX sh with find/tar/df on this machine");
        await WriteAsync(Install, OldInstall());
        await WriteAsync(Payload, NewVersion());
        await using (var file = File.Create(FullTar))
        await using (var gz = new GZipStream(file, CompressionLevel.Fastest))
        await using (var tar = new TarWriter(gz, TarEntryFormat.Pax))
        {
            foreach (var (name, content) in NewVersion())
            {
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "./" + name)
                {
                    DataStream = new MemoryStream(Encoding.ASCII.GetBytes(content)),
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite |
                           (name.Contains('.') && name != "BeagleTerm.SessionServer" ? UnixFileMode.None : UnixFileMode.UserExecute),
                });
            }
        }
        return ServerVersionHash.ComputeDirectory(Payload)!;
    }

    private static async Task WriteAsync(string directory, Dictionary<string, string> files)
    {
        foreach (var (name, content) in files)
        {
            var path = Path.Combine(directory, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content);
        }
    }

    private string Inventory() => Run(ChangedFilesUpload.InventoryScript(Layout,
        ServerVersionHash.EnumerateManifestFiles(Payload).Select(f => f.Relative))!);

    private Task<ChangedFilesUpload.Built?> BuildAsync(string hash) =>
        ChangedFilesUpload.BuildAsync(FullTar, hash, ChangedFilesUpload.ParseInventory(Inventory()), Upload, default);

    private StagedDeploy.Report Stage(string hash, bool changedOnly = true) => StagedDeploy.Parse(Run(
        StagedDeploy.PrepareScript(new StagedDeploy.PrepareSpec(Layout, Token,
            TarSetup: $"_TAR=\"$HOME/{Layout.UploadFileName(Token)}\" && [ -f \"$_TAR\" ]", RemoveTar: true,
            UseFd: false, LocalHash: hash, RequiredKb: 1, DotnetWord: null, ChangedOnly: changedOnly))));

    /// <summary>Exactly the payload's files, with their contents; only the server and the marker have their installed names.</summary>
    private void AssertStagedIsThePayload(string hash)
    {
        Assert.Equal(hash, File.ReadAllText(Path.Combine(Staged, ".version")).Trim());
        var want = NewVersion();
        want["workspace-server"] = want["BeagleTerm.SessionServer"];
        want.Remove("BeagleTerm.SessionServer");
        var have = Directory.EnumerateFiles(Staged, "*", SearchOption.AllDirectories)
            .Select(f => (Name: Path.GetRelativePath(Staged, f).Replace('\\', '/'), Text: File.ReadAllText(f)))
            .Where(f => f.Name != ".version").ToDictionary(f => f.Name, f => f.Text);
        Assert.Equal(want.OrderBy(f => f.Key, StringComparer.Ordinal), have.OrderBy(f => f.Key, StringComparer.Ordinal));
    }

    private void AssertInstallUntouched()
    {
        foreach (var (name, content) in OldInstall()) Assert.Equal(content, File.ReadAllText(Path.Combine(Install, name)));
    }

    private void AssertNoLeftovers() =>
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(Home), p => Path.GetFileName(p).StartsWith(".beagle-term.", StringComparison.Ordinal));

    private static readonly string? Sh = OperatingSystem.IsWindows()
        ? new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(f => Path.Combine(Environment.GetFolderPath(f), "Git", "usr", "bin", "sh.exe")).FirstOrDefault(File.Exists)
        : File.Exists("/bin/sh") ? "/bin/sh" : null;

    /// <summary>Runs <paramref name="script"/> with HOME pointed at the temp home; returns stdout.</summary>
    private string Run(string script)
    {
        var start = new ProcessStartInfo(LaunchDirectory.Program(Sh!))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(script);
        // The child's own environment, never this process's (.claude/rules/test-hygiene R1).
        start.Environment["HOME"] = Home.Replace('\\', '/');
        start.Environment["PATH"] = Path.GetDirectoryName(Sh) + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(TestTimeouts.Hang), "the deploy script did not finish");
        errors.GetAwaiter().GetResult();
        return output.GetAwaiter().GetResult();
    }
}
