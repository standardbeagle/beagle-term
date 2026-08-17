using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Deployment;

/// <summary>
/// The staleness hash is the entire remote-upgrade mechanism: the remote stores the string we
/// wrote at deploy time, and a later connect redeploys only when the local value differs.
///
/// <para>
/// It used to hash <c>BeagleTerm.SessionServer.dll</c> alone — one file out of 109 in the
/// framework-dependent payload and 296 in the self-contained one. A release that changed only
/// <c>BeagleTerm.Core.dll</c>, <c>.Services.dll</c>, <c>.Capabilities.dll</c>, the embedded
/// PsBash module or any dependency produced an identical hash, so every remote host kept
/// running the old server indefinitely with nothing reported. The shipped artifacts showed it
/// plainly: <c>linux-x64.hash</c> and <c>linux-x64-fd.hash</c> were byte-identical across a
/// 139&#160;MB and a 60&#160;MB payload.
/// </para>
/// </summary>
public class ServerVersionHashTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "beagle-hash-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    /// <summary>Builds a payload directory from (relative path, content) pairs.</summary>
    private string Payload(string name, params (string Path, string Content)[] files)
    {
        var dir = Path.Combine(_root, name);
        foreach (var (relative, content) in files)
        {
            var full = Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        return dir;
    }

    [Fact]
    public void ChangingAnyFileChangesTheHash()
    {
        // The regression this whole change exists for. BeagleTerm.Core.dll is not the server
        // DLL, and a release that only touches it must still reach every remote host.
        var a = Payload("a",
            ("BeagleTerm.SessionServer.dll", "server-v1"),
            ("BeagleTerm.Core.dll", "core-v1"));
        var b = Payload("b",
            ("BeagleTerm.SessionServer.dll", "server-v1"),
            ("BeagleTerm.Core.dll", "core-v2"));

        Assert.NotEqual(ServerVersionHash.ComputeDirectory(a), ServerVersionHash.ComputeDirectory(b));
    }

    [Fact]
    public void AddingAFileChangesTheHash()
    {
        var a = Payload("a", ("BeagleTerm.SessionServer.dll", "v1"));
        var b = Payload("b",
            ("BeagleTerm.SessionServer.dll", "v1"),
            ("PsBash/PsBash.psm1", "module"));

        Assert.NotEqual(ServerVersionHash.ComputeDirectory(a), ServerVersionHash.ComputeDirectory(b));
    }

    [Fact]
    public void IdenticalPayloadsInDifferentDirectoriesHashTheSame()
    {
        // Stability matters as much as sensitivity: a hash that moved on every build would
        // redeploy 139 MB on every single connect.
        var a = Payload("a", ("x.dll", "same"), ("sub/y.dll", "same-too"));
        var b = Payload("b", ("x.dll", "same"), ("sub/y.dll", "same-too"));

        Assert.Equal(ServerVersionHash.ComputeDirectory(a), ServerVersionHash.ComputeDirectory(b));
    }

    [Fact]
    public void FileNameIsPartOfTheIdentity()
    {
        // Same bytes under a different name is a different payload — otherwise a rename that
        // changes which file the daemon loads would go undetected.
        var a = Payload("a", ("one.dll", "content"));
        var b = Payload("b", ("two.dll", "content"));

        Assert.NotEqual(ServerVersionHash.ComputeDirectory(a), ServerVersionHash.ComputeDirectory(b));
    }

    [Fact]
    public void PdbsAreExcluded()
    {
        // Deploy deletes *.pdb on the remote, so hashing them locally would make the payload
        // permanently differ from what is installed — a redeploy on every connect, forever.
        var without = Payload("a", ("x.dll", "content"));
        var with = Payload("b", ("x.dll", "content"), ("x.pdb", "symbols"));

        Assert.Equal(ServerVersionHash.ComputeDirectory(without), ServerVersionHash.ComputeDirectory(with));
    }

    [Fact]
    public void ManifestOrderIsOrdinalByRelativePath()
    {
        // The ordering is a contract with scripts/build.sh (LC_ALL=C sort). Ordinal puts
        // uppercase before lowercase; a culture-aware sort would interleave them and the two
        // implementations would disagree about one payload.
        var dir = Payload("a", ("b.dll", "1"), ("A.dll", "2"), ("sub/c.dll", "3"));

        var order = ServerVersionHash.EnumerateManifestFiles(dir).Select(f => f.Relative).ToList();

        Assert.Equal(["A.dll", "b.dll", "sub/c.dll"], order);
    }

    [Fact]
    public void MissingDirectoryIsNullNotAnEmptyHash()
    {
        // Null means "cannot tell", which ServerDeployment.Evaluate treats as "do not redeploy".
        // An empty-directory hash would be a real-looking value that never matches any remote,
        // producing an unconditional redeploy.
        Assert.Null(ServerVersionHash.ComputeDirectory(Path.Combine(_root, "does-not-exist")));
    }
}
