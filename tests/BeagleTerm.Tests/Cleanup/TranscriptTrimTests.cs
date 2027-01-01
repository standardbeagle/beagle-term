using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.Cleanup;
using Xunit;

namespace BeagleTerm.Tests.Cleanup;

/// <summary>What of a transcript goes, line by line, and what its own check lets through.</summary>
public sealed class TranscriptTrimTests
{
    private static readonly string Long = new('x', 5000);

    private static List<string> Trim(params string[] lines)
    {
        var trim = new TranscriptTrim();
        var next = lines.Select(l => trim.Line(Encoding.UTF8.GetBytes(l))).ToList();
        foreach (var (a, b) in lines.Zip(next)) trim.Check(Encoding.UTF8.GetBytes(a), b);
        return [.. next.Select(Encoding.UTF8.GetString)];
    }

    private static string Result(object content, string id = "t1", bool? isError = null) =>
        JsonSerializer.Serialize(new { type = "user", message = new { content = new[] { new { type = "tool_result", tool_use_id = id, content, is_error = isError } } } });

    [Fact]
    public void ALongOutput_BecomesAMarker_InTheResultAndOnTheScreen()
    {
        var lines = Trim(CleanupRig.Call("t1"), CleanupRig.Result("t1", Long));
        var line = JsonDocument.Parse(lines[1]).RootElement;
        Assert.Equal("[output removed by BeagleTerm: 5000 bytes, text]", line.GetProperty("message").GetProperty("content")[0].GetProperty("content").GetString());
        Assert.Equal("[output removed by BeagleTerm: 5000 bytes, text]", line.GetProperty("toolUseResult").GetProperty("stdout").GetString());
        Assert.Equal("t1", line.GetProperty("message").GetProperty("content")[0].GetProperty("tool_use_id").GetString());
    }

    [Fact]
    public void EveryOtherByte_StaysAsItWas()
    {
        // Spaces, an escape, a number and a name written twice: nothing a second writer would write the same.
        var line = "{ \"type\":\"user\", \"n\":1.0, \"n\":2e0, \"s\":\"\\u00e9\", \"message\":{\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"t1\",\"content\":\"" + Long + "\"}]} }\r\n";
        Assert.Equal(line.Replace(Long, "[output removed by BeagleTerm: 5000 bytes, text]"), Trim(CleanupRig.Call("t1"), line)[1]);
    }

    [Fact]
    public void WhatSomebodySaid_Stays()
    {
        string[] lines =
        [
            CleanupRig.Word(Long),
            JsonSerializer.Serialize(new { type = "assistant", message = new { content = new[] { new { type = "text", text = Long } } } }),
            CleanupRig.Call("t1"), Result(Long, isError: true),
            Result(Long, id: "never-called"),
            .. new[] { "Agent", "Task", "AskUserQuestion", "ExitPlanMode", "mcp__x__interview_ask", "mcp__x__notice_wait", "Skill" }
                .SelectMany((tool, i) => new[] { CleanupRig.Call($"k{i}", tool), CleanupRig.Result($"k{i}", Long) }),
            "not json \"tool_result\"" + Long,
        ];
        Assert.Equal(lines, Trim(lines));
    }

    [Fact]
    public void AnAnswerThroughAnotherTool_Stays()
    {
        var call = JsonSerializer.Serialize(new { type = "assistant", message = new { content = new[] { new { type = "tool_use", id = "t1", name = "execute_tool", input = new { tool_name = "interview_ask" } } } } });
        Assert.Equal([call, Result(Long)], Trim(call, Result(Long)));
    }

    [Fact]
    public void APicture_BecomesAText_AndAShortOneStays()
    {
        object Picture(string data) => new { type = "image", source = new { type = "base64", media_type = "image/png", data }, cache_control = new { type = "ephemeral" } };
        var content = JsonDocument.Parse(Trim(CleanupRig.Call("t1"), Result(new[] { Picture(Long), Picture("abc") }))[1]).RootElement.GetProperty("message").GetProperty("content")[0].GetProperty("content");
        Assert.Equal("[output removed by BeagleTerm: 5000 bytes, image/png]", content[0].GetProperty("text").GetString());
        Assert.Equal("ephemeral", content[0].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal("image", content[1].GetProperty("type").GetString());
    }

    [Fact]
    public void TheScreensCopy_StaysWithAResultThatStays()
    {
        var line = JsonSerializer.Serialize(new
        {
            type = "user",
            message = new { content = new object[] { new { type = "tool_result", tool_use_id = "t1", content = Long }, new { type = "tool_result", tool_use_id = "t2", content = "no", is_error = true } } },
            toolUseResult = new { stdout = Long },
        });
        var trimmed = JsonDocument.Parse(Trim(CleanupRig.Call("t1"), CleanupRig.Call("t2"), line)[2]).RootElement;
        Assert.NotEqual(Long, trimmed.GetProperty("message").GetProperty("content")[0].GetProperty("content").GetString());
        Assert.Equal(Long, trimmed.GetProperty("toolUseResult").GetProperty("stdout").GetString());
    }

    [Fact]
    public void TheCopyOfARequest_LosesOnlyWhatTheResultLost()
    {
        string Copy(string id, string text) => JsonSerializer.Serialize(new { type = "api-request-blob", message = new { content = new[] { new { type = "tool_result", tool_use_id = id, content = text } } } });
        var lines = Trim(CleanupRig.Call("t1"), CleanupRig.Result("t1", Long), Copy("t1", Long), Copy("t1", Long + "y"));
        Assert.DoesNotContain(Long, lines[2], StringComparison.Ordinal);
        Assert.Contains(Long, lines[3], StringComparison.Ordinal);
    }

    [Fact]
    public void TheCheck_RefusesEveryOtherChange()
    {
        var (call, line) = (CleanupRig.Call("t1"), CleanupRig.Result("t1", Long));
        var trim = new TranscriptTrim();
        trim.Line(Encoding.UTF8.GetBytes(call));
        var good = Encoding.UTF8.GetString(trim.Line(Encoding.UTF8.GetBytes(line)));
        void Refuses(string before, string after) => Assert.Throws<InvalidDataException>(() => trim.Check(Encoding.UTF8.GetBytes(before), Encoding.UTF8.GetBytes(after)));
        trim.Check(Encoding.UTF8.GetBytes(line), Encoding.UTF8.GetBytes(good));
        Refuses(line, good.Replace("5000 bytes", "5001 bytes"));
        Refuses(line, line.Replace(Long, "gone"));
        Refuses(line, good.Replace("false", "true"));
        Refuses(line, good.Replace("\"interrupted\":false", "\"interrupted\":false,\"more\":1"));
        Refuses(line, good + "\n");
        Refuses(call, call.Replace("make", "fake"));
        Refuses(CleanupRig.Word(Long), CleanupRig.Word("[output removed by BeagleTerm: 5000 bytes, text]"));
    }

    [Fact]
    public void WhereAThreadCameFrom_IsNoted()
    {
        var (a, b, c) = (CleanupRig.NewThread(), CleanupRig.NewThread(), CleanupRig.NewThread());
        var trim = new TranscriptTrim();
        trim.Line(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "user", forkedFrom = new { sessionId = a } })));
        trim.Line(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "derived-from", sessions = new object[] { new { id = b, via = "clear" }, new { id = c, via = "subprocess" } } })));
        Assert.Equal(new[] { a, b }.Order(), trim.CameFrom.Order());
    }
}
