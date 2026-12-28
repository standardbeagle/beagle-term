using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Posts;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>The kinds of file a question asks for. The cases of <see cref="Fits"/> are those of <c>file-kinds.test.ts</c>, with the name and the type as they are stored.</summary>
public sealed class FileKindsTests
{
    [Theory]
    [InlineData("[]", "a.txt", "text/plain", true)]
    [InlineData("[\".pdf\"]", "Plan.PDF", null, true)]
    [InlineData("[\".pdf\"]", "notapdf", "application/pdf", false)]
    [InlineData("[\".pdf\"]", "a.pdf.exe", null, false)]
    [InlineData("[\"image/*\"]", "a.png", "image/png", true)]
    [InlineData("[\"image/*\"]", "a.txt", "text/plain", false)]
    [InlineData("[\"image/*\"]", "a.txt", "text/plain; charset=utf-8", false)]
    [InlineData("[\"image/*\"]", "a.heic", null, true)]
    [InlineData("[\"text/csv\"]", "a.csv", "text/csv; charset=utf-8", true)]
    [InlineData("[\"text/csv\"]", "a.txt", "text/plain", false)]
    [InlineData("[\"image/*\", \".pdf\"]", "a.pdf", "application/pdf", true)]
    [InlineData("[\".env\"]", ".env", null, true)]
    [InlineData("[\".env\"]", "prod.env", null, true)]
    public void Fits(string kinds, string name, string? type, bool fits) =>
        Assert.Equal(fits, FileKinds.Fit(JsonSerializer.Deserialize<string[]>(kinds)!, PasteRpcHandler.SafeName(name), PasteRpcHandler.CleanType(type)));

    [Theory]
    [InlineData("{}", null)]
    [InlineData("{\"files\":false}", null)]
    [InlineData("{\"files\":true}", "")]
    [InlineData("{\"files\":[]}", "")]
    [InlineData("{\"files\":[\".PDF\",\".pdf\",\"image/*\"]}", ".pdf image/*")]
    public void Asked(string question, string? kinds)
    {
        var asked = FileKinds.Parse(JsonDocument.Parse(question).RootElement, out var error);
        Assert.Null(error);
        Assert.Equal(kinds, asked is null ? null : string.Join(' ', asked));
    }

    [Theory]
    [InlineData("\"pdf\"")]
    [InlineData("[\"pdf\"]")]
    [InlineData("[\"*/*\"]")]
    [InlineData("[\".pdf\\n\"]")]
    [InlineData("[\".a,.b\"]")]
    [InlineData("[7]")]
    public void Not_kinds(string files)
    {
        Assert.Null(FileKinds.Parse(JsonDocument.Parse($"{{\"files\":{files}}}").RootElement, out var error));
        Assert.NotNull(error);
    }
}
