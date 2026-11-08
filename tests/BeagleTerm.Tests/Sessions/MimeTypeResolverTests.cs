using Xunit;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Tests.Sessions;

public class MimeTypeResolverTests
{
    [Theory]
    [InlineData("photo.png", "image/png")]
    [InlineData("photo.jpg", "image/jpeg")]
    [InlineData("photo.jpeg", "image/jpeg")]
    [InlineData("photo.gif", "image/gif")]
    [InlineData("photo.bmp", "image/bmp")]
    [InlineData("photo.svg", "image/svg+xml")]
    [InlineData("photo.webp", "image/webp")]
    [InlineData("favicon.ico", "image/x-icon")]
    public void GetMimeType_Images(string path, string expected)
    {
        Assert.Equal(expected, MimeTypeResolver.GetMimeType(path));
    }

    [Theory]
    [InlineData("doc.pdf", "application/pdf")]
    [InlineData("page.html", "text/html")]
    [InlineData("page.htm", "text/html")]
    [InlineData("readme.txt", "text/plain")]
    [InlineData("data.csv", "text/csv")]
    [InlineData("config.json", "application/json")]
    [InlineData("feed.xml", "application/xml")]
    [InlineData("notes.md", "text/markdown")]
    public void GetMimeType_Documents(string path, string expected)
    {
        Assert.Equal(expected, MimeTypeResolver.GetMimeType(path));
    }

    [Theory]
    [InlineData("video.mp4", "video/mp4")]
    [InlineData("video.webm", "video/webm")]
    [InlineData("video.avi", "video/x-msvideo")]
    public void GetMimeType_Video(string path, string expected)
    {
        Assert.Equal(expected, MimeTypeResolver.GetMimeType(path));
    }

    [Theory]
    [InlineData("audio.mp3", "audio/mpeg")]
    [InlineData("audio.wav", "audio/wav")]
    [InlineData("audio.ogg", "audio/ogg")]
    public void GetMimeType_Audio(string path, string expected)
    {
        Assert.Equal(expected, MimeTypeResolver.GetMimeType(path));
    }

    [Theory]
    [InlineData("archive.zip", "application/zip")]
    [InlineData("archive.gz", "application/gzip")]
    [InlineData("archive.tar", "application/x-tar")]
    public void GetMimeType_Archives(string path, string expected)
    {
        Assert.Equal(expected, MimeTypeResolver.GetMimeType(path));
    }

    [Theory]
    [InlineData("app.js", "text/javascript")]
    [InlineData("style.css", "text/css")]
    [InlineData("module.wasm", "application/wasm")]
    public void GetMimeType_Code(string path, string expected)
    {
        Assert.Equal(expected, MimeTypeResolver.GetMimeType(path));
    }

    [Fact]
    public void GetMimeType_UnknownExtension_ReturnsOctetStream()
    {
        Assert.Equal("application/octet-stream", MimeTypeResolver.GetMimeType("file.xyz"));
    }

    [Fact]
    public void GetMimeType_NoExtension_ReturnsOctetStream()
    {
        Assert.Equal("application/octet-stream", MimeTypeResolver.GetMimeType("Makefile"));
    }

    [Fact]
    public void GetMimeType_CaseInsensitive()
    {
        Assert.Equal("image/png", MimeTypeResolver.GetMimeType("PHOTO.PNG"));
        Assert.Equal("application/pdf", MimeTypeResolver.GetMimeType("doc.PDF"));
    }

    [Fact]
    public void GetMimeType_FullPath()
    {
        Assert.Equal("image/png", MimeTypeResolver.GetMimeType("/home/user/photos/pic.png"));
        Assert.Equal("text/html", MimeTypeResolver.GetMimeType("/var/www/index.html"));
    }

    [Theory]
    [InlineData("a.mkv", "video/x-matroska")]
    [InlineData("a.mov", "video/quicktime")]
    [InlineData("a.m4v", "video/mp4")]
    [InlineData("a.m4a", "audio/mp4")]
    [InlineData("a.flac", "audio/flac")]
    [InlineData("a.opus", "audio/ogg")]
    [InlineData("a.aac", "audio/aac")]
    [InlineData("a.avif", "image/avif")]
    public void GetMimeType_MediaThePanelCanPlay(string path, string expected)
    {
        Assert.Equal(expected, MimeTypeResolver.GetMimeType(path));
    }

    /// <summary>
    /// The viewer decides what to do with a file from the app's table and then loads the bytes with
    /// the daemon's content type. When the daemon's was missing .mkv, the viewer picked the media
    /// player and the browser was handed octet-stream — a download instead of a video.
    /// </summary>
    [Theory]
    [InlineData(".png")] [InlineData(".jpg")] [InlineData(".gif")] [InlineData(".webp")] [InlineData(".svg")]
    [InlineData(".avif")] [InlineData(".mp4")] [InlineData(".webm")] [InlineData(".mkv")] [InlineData(".mov")]
    [InlineData(".avi")] [InlineData(".mp3")] [InlineData(".wav")] [InlineData(".ogg")] [InlineData(".flac")]
    [InlineData(".aac")] [InlineData(".m4a")] [InlineData(".pdf")]
    public void DaemonAndViewerAgreeOnMedia(string ext)
    {
        var viewer = BeagleTerm.App.Handlers.MimeTypes.GetMimeType("f" + ext);
        Assert.NotEqual("application/octet-stream", viewer);
        Assert.Equal(viewer, MimeTypeResolver.GetMimeType("f" + ext));
    }
}
