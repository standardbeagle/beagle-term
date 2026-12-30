using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer.Pages;
using Xunit;

namespace BeagleTerm.Tests.Surfaces;

public class PageJsonTests
{
    /// <summary>Characters that JSON escapes, and a pair of surrogates over each place where the page may be cut.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void APage_IsSpelledAsWhenWrittenWhole(int shift)
    {
        var html = new string('a', shift) + string.Concat(Enumerable.Repeat("<p class=\"x\">é😀\u0001\n</p>", 5_000));
        var rest = new JsonObject { ["values"] = new JsonObject { ["n"] = 1 }, ["none"] = null };

        var made = PageJson.WithHtml(rest, html);

        rest["html"] = html;
        Assert.Equal(JsonSerializer.Serialize(rest), made.GetRawText());
        Assert.Equal(html, made.GetProperty("html").GetString());
    }

    [Fact]
    public void APage_ReplacesTheOneThere() =>
        Assert.Equal("""{"a":1,"html":""}""", PageJson.WithHtml(new JsonObject { ["html"] = "old", ["a"] = 1 }, "").GetRawText());

    /// <summary>
    /// Written whole, this page of 8 MB takes 203 MB, for a string rents six characters' room for each of its own. In pieces it takes
    /// 35 MB: the text written, the element's copy, and what the parser rents.
    /// </summary>
    [Fact]
    public void ALargePage_TakesAFewTimesItsSize_NotRoomForEveryCharacterEscaped()
    {
        var html = "<img src=\"" + new string('a', 8 * 1024 * 1024) + "\">";
        var rest = new JsonObject();
        var before = GC.GetAllocatedBytesForCurrentThread();
        PageJson.WithHtml(rest, html);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 6L * html.Length);
    }
}
