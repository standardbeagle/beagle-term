using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// A remote with 1.5 MB to send over the host's git, in pieces with a pause between them, and a checkout that has nothing of it.
/// </summary>
internal sealed class SlowRemote(string folder)
{
    public string Remote { get; } = Path.Combine(folder, "remote.git");
    public string Checkout { get; } = Path.Combine(folder, "app");
    public string Packs => Path.Combine(Checkout, ".git", "objects", "pack");

    public static async Task<string> Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git",
            ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TestTimeouts.Hang, NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    /// <summary>A checkout without a remote.</summary>
    public Task Empty() => Git(folder, "init", "-q", "-b", "main", Checkout);

    /// <summary>Makes both, and returns the remote's commit. With <paramref name="stall"/> it sends the first pieces and then nothing.</summary>
    public async Task<string> Create(bool stall = false)
    {
        var other = Path.Combine(folder, "other");
        await Git(folder, "init", "-q", "-b", "main", other);
        var bytes = new byte[1_500_000];
        new Random(1).NextBytes(bytes);
        await File.WriteAllBytesAsync(Path.Combine(other, "big"), bytes);
        await Git(other, "add", "big");
        await Git(other, "commit", "-q", "-m", "big");
        await Git(folder, "clone", "-q", "--bare", other, Remote);
        await Empty();
        await Git(Checkout, "remote", "add", "origin", Remote);
        // So few objects would be unpacked one by one.
        await Git(Checkout, "config", "fetch.unpackLimit", "1");
        var script = Path.Combine(folder, "slow.sh").Replace('\\', '/');
        await File.WriteAllTextAsync(script, "n=0\ngit upload-pack \"$@\" | while :; do\n  dd bs=32768 count=1 2>/dev/null > \"$0.part\"\n  [ -s \"$0.part\" ] || break\n  cat \"$0.part\" || break\n"
            + (stall ? "  n=$((n+1)); [ $n -lt 12 ] || sleep 30\n" : "") + "  sleep 0.05\ndone\n");
        await Git(Checkout, "config", "remote.origin.uploadpack", $"sh '{script}'");
        return await Git(other, "rev-parse", "HEAD");
    }

    /// <summary>The names of git's temporary files in the checkout.</summary>
    public string[] Temporary() => [.. Directory.EnumerateFiles(Packs, "tmp_*").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    /// <summary>Until the checkout has a part of the download.</summary>
    public async Task PartIsHere()
    {
        using var bound = TestTimeouts.HangToken();
        while (!Temporary().Any(f => new FileInfo(Path.Combine(Packs, f)) is { Exists: true, Length: > 0 })) await Task.Delay(20, bound.Token);
    }
}
