using System.Text;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// Probe: does a PTY preserve a single long line, or does the console host re-wrap it at the
/// terminal width? The Claude chat parses one JSON object per line, so a wrap inserted mid-line
/// silently destroys the protocol.
/// </summary>
public class PtyLongLineProbeTests
{
    [SkippableFact]
    [Trait("Category", "Live")]
    public async Task Pty_PreservesLongLine_AtEightyColumns()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "ConPTY probe is Windows-specific");

        var script = Path.Combine(Path.GetTempPath(), $"pty-probe-{Guid.NewGuid():N}.js");
        var payload = new string('x', 400);
        await File.WriteAllTextAsync(script,
            $"process.stdout.write('{payload}\\n');\n" +
            "setTimeout(() => process.exit(0), 1200);\n");

        try
        {
            var connection = await PtyProvider.SpawnAsync(new PtyOptions
            {
                App = "node",
                CommandLine = [script],
                Cols = 80,
                Rows = 24,
                Cwd = Path.GetTempPath(),
                Name = "pty-long-line-probe",
                Environment = new Dictionary<string, string>()
            }, CancellationToken.None);

            var sb = new StringBuilder();
            var buffer = new byte[8192];
            using var cts = TestTimeouts.HangToken();
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var read = await connection.ReaderStream.ReadAsync(buffer, cts.Token);
                    if (read <= 0) break;
                    sb.Append(Encoding.UTF8.GetString(buffer, 0, read));
                    if (sb.ToString().Contains(payload)) break;
                }
            }
            catch (OperationCanceledException) { }

            var output = sb.ToString();
            Assert.True(
                output.Contains(payload),
                $"PTY re-wrapped a {payload.Length}-char line at 80 columns — a line-delimited " +
                $"JSON protocol cannot survive this transport. Raw output:\n{output}");
        }
        finally
        {
            try { File.Delete(script); } catch { }
        }
    }
}
