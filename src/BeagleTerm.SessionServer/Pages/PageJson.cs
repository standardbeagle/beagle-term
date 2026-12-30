using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.SessionServer.Pages;

/// <summary>A page put into the JSON it is shown from (<c>data.html</c>).</summary>
internal static class PageJson
{
    /// <summary>
    /// How much of a page is escaped at a time. Written whole, a string rents room for every character spelled as six: 256 MB for a
    /// page of 16 MB, which the shared pool then keeps.
    /// </summary>
    private const int SegmentChars = 16 * 1024;

    /// <summary><paramref name="rest"/> with <paramref name="html"/> as its page, in place of one it has.</summary>
    internal static JsonElement WithHtml(JsonObject rest, string html)
    {
        var buffer = new ArrayBufferWriter<byte>(html.Length + html.Length / 8 + 1024);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            foreach (var (name, value) in rest)
            {
                if (name == "html") continue;
                json.WritePropertyName(name);
                if (value is null) json.WriteNullValue();
                else value.WriteTo(json);
            }
            json.WritePropertyName("html");
            var left = html.AsSpan();
            while (left.Length > SegmentChars)
            {
                json.WriteStringValueSegment(left[..SegmentChars], isFinalSegment: false);
                json.Flush();
                left = left[SegmentChars..];
            }
            json.WriteStringValueSegment(left, isFinalSegment: true);
            json.WriteEndObject();
        }
        return JsonElement.Parse(buffer.WrittenSpan);
    }
}
