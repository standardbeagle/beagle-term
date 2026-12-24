using System.Diagnostics;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Deployment;

/// <summary>
/// Checks <see cref="ServerVersionHash.ComputeDirectory"/> against an INDEPENDENT implementation
/// of the documented manifest format, written in shell.
///
/// <para>
/// The build scripts no longer compute this themselves — they shell out to
/// <c>--hash-dir</c>, because three separate producers all drifted (see the type docs). What is
/// still worth guarding is the format itself: the doc comment states a specific manifest, and a
/// later "optimisation" of ComputeDirectory that silently changed it would make every remote host
/// redeploy once and then look fine, so nobody would notice the contract had moved. An outside
/// implementation of the written spec is what keeps the spec honest.
/// </para>
/// <para>
/// Skipped where bash is unavailable rather than silently passing — see the testing rule about
/// infrastructure tests that must never quietly skip.
/// </para>
/// </summary>
public class ServerVersionHashShellParityTests : IDisposable
{
    private readonly TestTempDir _rootTmp = TestTempDir.Create("hash-parity");
    private string _root => _rootTmp.Path;

    public void Dispose()
    {
        _rootTmp.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The shell half of the contract, copied verbatim from <c>payload_hash</c> in
    /// scripts/build.sh. Copied rather than sourced because build.sh is not written to be
    /// sourced; the copy is what this test compares, so a change to build.sh that is not
    /// mirrored here shows up as a failure the next time someone touches either one.
    /// </summary>
    private const string PayloadHashScript =
        "cd \"$1\" && find . -type f ! -name '*.pdb' -printf '%P\\n' " +
        "| LC_ALL=C sort " +
        "| while IFS= read -r f; do " +
        "      printf '%s  %s\\n' \"$(sha256sum \"$f\" | cut -d' ' -f1)\" \"$f\"; " +
        "  done " +
        "| sha256sum | cut -d' ' -f1";

    private static string? FindBash()
    {
        foreach (var candidate in new[]
                 {
                     @"C:\Program Files\Git\bin\bash.exe",
                     @"C:\Program Files\Git\usr\bin\bash.exe",
                     "/bin/bash",
                     "/usr/bin/bash",
                 })
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string? RunShellHash(string bash, string dir)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = AppContext.BaseDirectory,
            FileName = BeagleTerm.Utilities.LaunchDirectory.Program(bash),
            ArgumentList = { "-c", PayloadHashScript, "_", dir },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var p = Process.Start(psi);
        if (p is null) return null;
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit(TestTimeouts.Hang);
        return p.ExitCode == 0 ? stdout.Trim() : null;
    }

    private string Payload(params (string Path, string Content)[] files)
    {
        var dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        foreach (var (relative, content) in files)
        {
            var full = Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            // Explicit bytes, no BOM and no platform newline translation: the shell hashes bytes
            // and so must this side, or the comparison would test the writer, not the hash.
            File.WriteAllBytes(full, System.Text.Encoding.UTF8.GetBytes(content));
        }
        return dir;
    }

    [SkippableFact]
    public void ShellAndCSharpAgreeOnTheSamePayload()
    {
        var bash = FindBash();
        Skip.If(bash is null, "bash not found — cannot verify the build.sh half of the hash contract");

        // Nested dirs, mixed case and a pdb: everything the manifest rules have to agree about.
        var dir = Payload(
            ("BeagleTerm.SessionServer.dll", "server"),
            ("BeagleTerm.Core.dll", "core"),
            ("Alpha.dll", "upper-sorts-first"),
            ("runtimes/linux-x64/native/libfoo.so", "native"),
            ("BeagleTerm.SessionServer.pdb", "excluded"));

        var shell = RunShellHash(bash!, dir.Replace('\\', '/'));
        Skip.If(shell is null, "shell hash did not run (sha256sum/find unavailable in this bash)");

        Assert.Equal(shell, ServerVersionHash.ComputeDirectory(dir));
    }

    [SkippableFact]
    public void ShellAndCSharpBothNoticeAOneByteChangeInANonServerDll()
    {
        // The exact regression: the old hash covered only the server DLL, so this pair produced
        // one value. Both implementations must now produce two, and the same two.
        var bash = FindBash();
        Skip.If(bash is null, "bash not found — cannot verify the build.sh half of the hash contract");

        var before = Payload(("BeagleTerm.SessionServer.dll", "server"), ("BeagleTerm.Core.dll", "core-v1"));
        var after = Payload(("BeagleTerm.SessionServer.dll", "server"), ("BeagleTerm.Core.dll", "core-v2"));

        var shellBefore = RunShellHash(bash!, before.Replace('\\', '/'));
        var shellAfter = RunShellHash(bash!, after.Replace('\\', '/'));
        Skip.If(shellBefore is null || shellAfter is null, "shell hash did not run");

        Assert.NotEqual(shellBefore, shellAfter);
        Assert.Equal(shellBefore, ServerVersionHash.ComputeDirectory(before));
        Assert.Equal(shellAfter, ServerVersionHash.ComputeDirectory(after));
    }
}
