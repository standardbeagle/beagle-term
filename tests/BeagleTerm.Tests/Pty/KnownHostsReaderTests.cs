using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

public class KnownHostsReaderTests
{
    [Fact]
    public void ListsPlainHosts_NewestFirst_OncePerHostAndPort()
    {
        var hosts = KnownHostsReader.Parse(
        [
            "old.example.com ssh-ed25519 AAAA",
            "10.0.0.7 ssh-ed25519 AAAA",
            "build4,10.0.0.4 ecdsa-sha2-nistp256 AAAA",
            "[10.0.0.9]:2222 ssh-ed25519 AAAA",
            "[10.0.0.10]:22 ssh-ed25519 AAAA",
            "10.0.0.7 ssh-rsa AAAA",
        ]);
        Assert.Equal(
            [("10.0.0.7", (int?)null), ("10.0.0.10", null), ("10.0.0.9", 2222), ("build4", null), ("old.example.com", null)],
            hosts);
    }

    [Fact]
    public void SkipsHashedMarkersPatternsAndComments()
    {
        var hosts = KnownHostsReader.Parse(
        [
            "# a comment",
            "|1|c2FsdA==|aGFzaA== ssh-ed25519 AAAA",
            "@cert-authority *.corp ssh-ed25519 AAAA",
            "@revoked bad.example ssh-ed25519 AAAA",
            "*.lan ssh-ed25519 AAAA",
            "!nope ssh-ed25519 AAAA",
            "",
            "nokey",
        ]);
        Assert.Empty(hosts);
    }

    [Fact]
    public void AMissingFileListsNothing()
        => Assert.Empty(KnownHostsReader.ListHosts(Path.Combine(Path.GetTempPath(), "bt-no-known-hosts-" + Guid.NewGuid())));

    [Fact]
    public void ReadsAFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "bt-known-hosts-" + Guid.NewGuid());
        try
        {
            File.WriteAllText(path, "a.lan ssh-ed25519 AAAA\nb.lan ssh-ed25519 AAAA\n");
            Assert.Equal(["b.lan", "a.lan"], KnownHostsReader.ListHosts(path).Select(h => h.Host));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ListsAtMostTheCap()
    {
        var lines = Enumerable.Range(0, KnownHostsReader.MaxHosts + 50).Select(i => $"h{i}.lan ssh-ed25519 AAAA");
        Assert.Equal(KnownHostsReader.MaxHosts, KnownHostsReader.Parse(lines).Count);
    }
}
