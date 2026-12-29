using System.Diagnostics;
using Xunit;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// A script that a test then starts. A child process writes it, never this one: a test beside it that starts a program at that moment
/// hands its child a copy of every open file, and Linux refuses to run a file that anyone still has open for writing ("Text file busy").
/// </summary>
internal static class TestProgram
{
    public static void Write(string path, string text)
    {
        var source = path + ".txt";
        File.WriteAllText(source, text);
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)! };
        foreach (var arg in new[] { "-c", "cp \"$1\" \"$2\" && chmod 700 \"$2\"", "sh", source, path }) psi.ArgumentList.Add(arg);
        using var copy = Process.Start(psi)!;
        Assert.True(copy.WaitForExit(TestTimeouts.Hang), $"{path} was not written");
        Assert.Equal(0, copy.ExitCode);
    }
}
