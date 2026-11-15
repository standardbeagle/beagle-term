using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Covers the <c>~/.psbashrc</c> startup-sourcing mechanism in <see cref="PowerShellHost"/>.
///
/// Like ps-bash's own ProfileLoadingTests, these assert the MECHANISM — does it source,
/// does the skip flag work, is a missing file harmless, is a syntax error surfaced without
/// killing the session — rather than any particular rc content. The rc home is isolated per
/// test via an injected <c>PSBASH_HOME</c> so the real user profile is never touched and
/// parallel tests don't collide.
/// </summary>
[Collection("PsRunspaceSerial")]
public class PsBashRcTests
{
    private static string CreateTempHome()
    {
        var dir = Path.Combine(Path.GetTempPath(), "beagle-psbashrc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempHome(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }

    private static IReadOnlyDictionary<string, string> HomeEnv(string home)
        => new Dictionary<string, string> { ["PSBASH_HOME"] = home };

    [Fact]
    public void Rc_ExportedVar_VisibleInRunspaceAfterStartup()
    {
        var home = CreateTempHome();
        try
        {
            File.WriteAllText(Path.Combine(home, ".psbashrc"), "export MY_RC_VAR=hello\n");

            using var host = new PowerShellHost("rc-export", environmentVariables: HomeEnv(home));

            var env = host.GetEnvironmentVariables();
            Assert.True(env.TryGetValue("MY_RC_VAR", out var value),
                "rc-exported variable should be present in the runspace environment");
            Assert.Equal("hello", value);
        }
        finally
        {
            DeleteTempHome(home);
        }
    }

    [Fact]
    public void Rc_NoProfile_NotSourced()
    {
        var home = CreateTempHome();
        try
        {
            File.WriteAllText(Path.Combine(home, ".psbashrc"), "export NOPROFILE_VAR=shouldnotappear\n");

            using var host = new PowerShellHost(
                "rc-noprofile", environmentVariables: HomeEnv(home), noPsBashProfile: true);

            // Asked of THIS host, not of the environment: a runspace's environment is the process's
            // (InitialSessionState.EnvironmentVariables writes PSBASH_HOME there too), so a host
            // another class builds at the same moment, with no PSBASH_HOME of its own, can source
            // this file and export NOPROFILE_VAR process-wide. That failed this test in every
            // broad run while it passed alone.
            Assert.Equal("none", host.PsBashRcSource);
        }
        finally
        {
            DeleteTempHome(home);
        }
    }

    [Fact]
    public void Rc_Missing_SessionStartsNormally()
    {
        var home = CreateTempHome(); // intentionally no .psbashrc written
        try
        {
            using var host = new PowerShellHost("rc-missing", environmentVariables: HomeEnv(home));

            // A missing rc is a silent no-op — the runspace must still be usable.
            var env = host.GetEnvironmentVariables();
            Assert.NotNull(env);
        }
        finally
        {
            DeleteTempHome(home);
        }
    }

    [Fact]
    public void Rc_SyntaxError_SurfacedToStderr_SessionStillStarts()
    {
        var home = CreateTempHome();
        var originalErr = Console.Error;
        var captured = new StringWriter();
        try
        {
            // `if true` with no `then`/`fi` is a bash parse error — the transpiler throws.
            File.WriteAllText(Path.Combine(home, ".psbashrc"), "if true\n");
            Console.SetError(captured);

            using var host = new PowerShellHost("rc-syntax", environmentVariables: HomeEnv(home));

            // Session must still be alive after the rc error.
            var env = host.GetEnvironmentVariables();
            Assert.NotNull(env);

            var stderr = captured.ToString();
            Assert.True(
                stderr.Contains("syntax error", StringComparison.OrdinalIgnoreCase)
                || stderr.Contains("psbashrc", StringComparison.OrdinalIgnoreCase),
                $"Expected stderr to mention a syntax error or psbashrc, got: {stderr}");
        }
        finally
        {
            Console.SetError(originalErr);
            DeleteTempHome(home);
        }
    }

    [Fact]
    public void Rc_DefaultContent_UsedWhenTargetHasNoOwnRc()
    {
        var home = CreateTempHome(); // no .psbashrc — the machine lacks its own
        try
        {
            using var host = new PowerShellHost(
                "rc-default", environmentVariables: HomeEnv(home),
                defaultPsBashRcContent: "export DEFAULT_RC_VAR=fromdefault\n");

            var env = host.GetEnvironmentVariables();
            Assert.True(env.TryGetValue("DEFAULT_RC_VAR", out var value),
                "configured default should apply when the machine has no ~/.psbashrc");
            Assert.Equal("fromdefault", value);
        }
        finally
        {
            DeleteTempHome(home);
        }
    }

    [Fact]
    public void Rc_OwnRc_TakesPrecedenceOverDefault()
    {
        var home = CreateTempHome();
        try
        {
            File.WriteAllText(Path.Combine(home, ".psbashrc"), "export OWN_VAR=own\n");

            // Use a default-var name unique to this test: `export` sets a PROCESS-level env
            // var (PowerShell $env:), which would otherwise leak in from another test in the
            // same process and make this absence check flaky.
            using var host = new PowerShellHost(
                "rc-precedence", environmentVariables: HomeEnv(home),
                defaultPsBashRcContent: "export PRECEDENCE_DEFAULT_VAR=fromdefault\n");

            var env = host.GetEnvironmentVariables();
            Assert.True(env.TryGetValue("OWN_VAR", out var own) && own == "own",
                "the machine's own ~/.psbashrc must be sourced");
            Assert.False(env.ContainsKey("PRECEDENCE_DEFAULT_VAR"),
                "the default must NOT apply when the machine has its own ~/.psbashrc");
        }
        finally
        {
            DeleteTempHome(home);
        }
    }

    [Fact]
    public void Rc_CommentsAndBlankLines_Ignored()
    {
        var home = CreateTempHome();
        try
        {
            File.WriteAllText(Path.Combine(home, ".psbashrc"),
                "# a comment\n\n   \nexport KEPT_VAR=kept\n# trailing comment\n");

            using var host = new PowerShellHost("rc-comments", environmentVariables: HomeEnv(home));

            var env = host.GetEnvironmentVariables();
            Assert.True(env.TryGetValue("KEPT_VAR", out var value));
            Assert.Equal("kept", value);
        }
        finally
        {
            DeleteTempHome(home);
        }
    }
}
