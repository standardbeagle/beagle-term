using BeagleTerm.PowerShell.Git;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Regression tests for the Git capability's output/editor bounds: unbounded stdout
/// capture, and the interactive editor git otherwise blocks on.
/// </summary>
public sealed class GitOutputBoundsTests
{
    [Fact]
    public async Task RunGitAsync_PinsNonInteractiveEditor()
    {
        var dir = Directory.CreateTempSubdirectory("beagle-git-editor-").FullName;
        try
        {
            var result = await new GitService().RunGitAsync(["var", "GIT_EDITOR"], dir);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("true", result.Stdout.Trim());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RunGitAsync_CapsCapturedStdout()
    {
        const long cap = 8L * 1024 * 1024;
        var huge = new string('x', (int)cap + 1024);
        var sut = new GitStatusService((_, _, _, _) => Task.FromResult((huge, "", 0)));

        var result = await sut.RunGitAsync(["status"], Environment.CurrentDirectory);

        Assert.True(result.Stdout.Length <= cap,
            $"captured {result.Stdout.Length} chars, cap is {cap}");
    }
}
