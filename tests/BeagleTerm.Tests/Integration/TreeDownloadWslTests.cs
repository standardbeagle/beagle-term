using System.Diagnostics;
using System.Text;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// The WSL folder download's scripts, RUN in a real distro: a tree made under the distro's own
/// <c>/tmp</c> (nested and empty directories, unicode, spaces, a symbolic link) is measured and copied
/// by <see cref="WslTreeDownloadScript"/> into a Windows staging directory through the distro's
/// <c>wslpath</c> — what <c>WslConnection.DownloadTreeAsync</c> runs. The link must arrive as a link.
/// Touches nothing but the two temp directories it makes.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TreeDownloadWslTests
{
    private static string? Distro =>
        Environment.GetEnvironmentVariable("BEAGLE_E2E_WSL_DISTRO") is { Length: > 0 } d && d != "default" ? d : null;

    [SkippableFact]
    public async Task WslScripts_CopyANestedTree_OntoTheWindowsDisk_KeepingTheLink()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "drives wsl.exe; Windows only");
        var (ready, readyOut, _) = await RunWslAsync("echo READY");
        Skip.If(ready != 0 || !readyOut.Contains("READY"), "no WSL distro answered");

        var (mk, src, mkErr) = await RunWslAsync(
            "S=$(mktemp -d) && mkdir -p \"$S/proj/nested/deeper\" \"$S/proj/empty\" && " +
            "printf alpha > \"$S/proj/a.txt\" && printf unicode > \"$S/proj/nested/deeper/ünï cødé.txt\" && " +
            "printf spaced > \"$S/proj/with space.txt\" && ln -s ../a.txt \"$S/proj/nested/link\" && echo \"$S/proj\"");
        Assert.True(mk == 0, mkErr);
        src = src.Trim();
        var staging = Path.Combine(TestTemp.Root, "beagle-wsl-dl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var (mc, mout, merr) = await RunWslAsync(WslTreeDownloadScript.BuildMeasure(src, staging));
            Assert.True(mc == 0, merr);
            Assert.True(TreeMeasureScript.Parse(mout).Bytes >= 18);

            var (cc, cout, cerr) = await RunWslAsync(WslTreeDownloadScript.BuildCopy(src, staging));
            Assert.True(cc == 0, cerr);
            Assert.Contains(WslTreeDownloadScript.ParseMethod(cout), new[] { "rsync", "cp" });

            Assert.Equal("alpha", File.ReadAllText(Path.Combine(staging, "a.txt")));
            Assert.Equal("unicode", File.ReadAllText(Path.Combine(staging, "nested", "deeper", "ünï cødé.txt")));
            Assert.Equal("spaced", File.ReadAllText(Path.Combine(staging, "with space.txt")));
            Assert.True(Directory.Exists(Path.Combine(staging, "empty")));
            var (lc, lout, _) = await RunWslAsync(
                "L=\"$(wslpath -u " + PosixShell.Quote(staging) + ")/nested/link\"; test -L \"$L\" && readlink \"$L\"");
            Assert.True(lc == 0, "the link did not arrive as a link");
            Assert.Equal("../a.txt", lout.Trim());
        }
        finally
        {
            await RunWslAsync("rm -rf " + PosixShell.Quote(src[..src.LastIndexOf('/')]));
            try { Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunWslAsync(string script)
    {
        var psi = new ProcessStartInfo("wsl.exe")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        if (Distro is { } distro) { psi.ArgumentList.Add("-d"); psi.ArgumentList.Add(distro); }
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add("sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        using var process = Process.Start(psi)!;
        using var cts = TestTimeouts.HangToken();
        var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = process.StandardError.ReadToEndAsync(cts.Token);
        await process.WaitForExitAsync(cts.Token);
        return (process.ExitCode, await stdout, await stderr);
    }
}
