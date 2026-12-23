using System.ComponentModel;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.SessionServer;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests;

/// <summary>What a log says of a command and of a payload: enough to follow what ran, nothing of what was passed.</summary>
public class CommandLogTests
{
    [Theory]
    [InlineData("claude", "claude (0 args)")]
    [InlineData("/usr/local/bin/claude --resume SECRET", "claude (2 args)")]
    [InlineData("API_KEY=SECRET npm run build", "npm (2 args)")]
    [InlineData("API_KEY='SECRET words' npm test", "npm (1 arg)")]
    [InlineData("API_KEY=$(cat SECRET) npm test", "a command (")]
    [InlineData("API_KEY=\\ SECRET npm", "a command (")]
    [InlineData("'SECRET text' | clip", "a command (")]
    [InlineData("echo 'SECRET", "a command (")]
    [InlineData("'/opt/my tools/run' SECRET", "run (1 arg)")]
    [InlineData(@"C:\Program Files\Git\bin\bash.exe -c SECRET", "bash.exe (2 args)")]
    [InlineData(@"& ""C:\Program Files\x\y.exe"" SECRET", "y.exe (1 arg)")]
    [InlineData(@"C:\bin\tool --config C:\private\SECRET.exe", "tool (2 args)")]
    [InlineData(@"C:\my tools\SECRET.exe", "a command (")]
    [InlineData(@"C:\Program Files\My App\SECRET.exe -x", "a command (")]
    [InlineData(@"C:\Users\Jo Doe\bin\run.cmd SECRET", "run.cmd (1 arg)")]
    [InlineData(@"C:\Users\tool.exe private\SECRET.exe", "tool.exe (1 arg)")]
    [InlineData(@"C:\Users\my tool.exe private\SECRET.exe", "a command (")]
    [InlineData(@"C:\Users\jo --as C:\Users\SECRET.exe", "jo (2 args)")]
    [InlineData("$env:TOKEN='private/SECRET'", "a command (0 args)")]
    [InlineData("$env:TOKEN='private/SECRET'; npm test", "a command (")]
    [InlineData("--token=a/SECRET", "a command (0 args)")]
    [InlineData("`echo a/SECRET`", "a command (")]
    [InlineData("$SECRET", "a command (0 args)")]
    [InlineData("", "a command (0 args)")]
    [InlineData(null, "a command (0 args)")]
    public void ACommand_IsItsProgramAndACount(string? command, string expected)
    {
        var said = CommandLog.Name(command);
        Assert.StartsWith(expected, said);
        Assert.DoesNotContain("SECRET", said);
        Assert.DoesNotContain("SECRET", CommandLog.Program(command));
    }

    [Fact]
    public void ArgumentsGivenApart_AreCounted() => Assert.Equal("git (3 args)", CommandLog.Name("git", ["-c", "SECRET", "push"]));

    [Fact]
    public void TheCount_IsTheSameWhereverTheWordsAre()
    {
        Assert.Equal(2, CommandLog.Args("npm run build"));
        Assert.Equal(2, CommandLog.Args("npm", ["run", "build"]));
    }

    [Fact]
    public void AFailedStart_KeepsTheReason_NotTheCommandLine()
    {
        var why = new Win32Exception(2, "No such file: /bin/tool SECRET");
        var start = CommandLog.StartFault("/bin/tool", ["SECRET"], new InvalidOperationException("Could not start terminal process /bin/tool SECRET", why));
        Assert.NotNull(start);
        Assert.Contains("tool (1 arg)", start.Message);
        Assert.Contains(new Win32Exception(2).Message, start.Message);
        Assert.Equal(2, Assert.IsType<Win32Exception>(start.InnerException).NativeErrorCode);
        var refused = CommandLog.StartFault("tool.cmd", ["SECRET%"], new ArgumentException("'SECRET%' contains '%'", "args"));
        Assert.NotNull(refused);
        Assert.Contains("tool.cmd (1 arg)", refused.Message);
        Assert.Equal("args", Assert.IsType<ArgumentException>(refused).ParamName);
        var range = Assert.IsType<ArgumentOutOfRangeException>(CommandLog.StartFault("tool", ["SECRET"], new ArgumentOutOfRangeException("cols", "SECRET", "too large")));
        Assert.Equal("cols", range.ParamName);
        // Process.Start's own: the file name in it is whatever it was given.
        var raw = Assert.IsType<Win32Exception>(CommandLog.StartFault("tool --token SECRET", null, new Win32Exception(2, "trying to start process 'tool --token SECRET'")));
        Assert.Equal(2, raw.NativeErrorCode);
        Assert.Contains("tool (2 args)", raw.Message);
        Assert.DoesNotContain("SECRET", start + " " + refused + " " + raw + " " + range);
        Assert.Null(CommandLog.StartFault("tool", ["SECRET"], new TimeoutException("no answer")));
    }

    [Fact]
    public void AMessageThatQuotesTheCommandForTheUser_IsSaidAnotherWayInTheLog()
    {
        Assert.Equal("Quoting: tool failed", CommandLog.Fault(new Quoting()));
        Assert.Equal("TimeoutException: no answer", CommandLog.Fault(new TimeoutException("no answer")));
    }

    [Fact]
    public void AnExceptionForTheUser_WrittenWhole_SaysNothingOfItEither()
    {
        var inner = new Win32Exception(2, "SECRET");
        foreach (Exception ex in new Exception[]
        {
            new AcpUserFacingException("'tool SECRET' is not installed", "tool is not installed", inner),
            new AcpRpcErrorException(-32000, "SECRET"),
            new ExecutableNotFoundException("tool --token SECRET", inner),
        })
        {
            Assert.Contains("SECRET", ex.Message);
            Assert.DoesNotContain("SECRET", $"{ex}");
            Assert.Contains(ex.GetType().Name, $"{ex}");
        }
        Assert.EndsWith("---> Win32Exception (2)", $"{new AcpUserFacingException("SECRET", "refused", inner)}");
    }

    [Fact]
    public void APayload_IsItsShape()
    {
        var said = PayloadLog.Shape(new
        {
            sessionId = "s-1",
            type = "toolCall",
            kind = "SECRET with a space",
            command = "SECRET",
            args = new[] { "SECRET" },
            env = new Dictionary<string, object> { ["MY KEY=SECRET"] = "SECRET", ["TOKEN"] = "SECRET", ["ID"] = "SECRET", ["MODE"] = "SECRET", ["PIN"] = 4711, ["PRIVATEKEYNAME"] = true },
            update = new { status = "completed" },
            exitCode = 3,
            ok = true,
        });
        Assert.Contains("sessionId=s-1", said);
        Assert.Contains("type=toolCall", said);
        Assert.Contains("args=[1]", said);
        Assert.Contains("exitCode=3", said);
        Assert.Contains("ok=true", said);
        Assert.Contains("status=completed", said);
        Assert.DoesNotContain("SECRET", said);
        Assert.DoesNotContain("4711", said);
        Assert.DoesNotContain("PRIVATEKEYNAME", said);
        Assert.Contains("env={6 fields}", said);
        Assert.Equal("(none)", PayloadLog.Shape(default(JsonElement)));
        Assert.True(PayloadLog.Shape(Enumerable.Range(0, 500).ToDictionary(i => "f" + i, i => i)).Length <= 401);
    }

    private sealed class Quoting() : Exception("'tool SECRET' failed"), IQuotesCommand
    {
        public string LogMessage => "tool failed";
    }
}
