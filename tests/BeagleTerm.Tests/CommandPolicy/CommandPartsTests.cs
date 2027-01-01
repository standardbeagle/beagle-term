using BeagleTerm.SessionServer.CommandPolicy;
using Xunit;

namespace BeagleTerm.Tests.CommandPolicy;

/// <summary>Which programs a command line runs, wherever in the line they are, and when that can't be told.</summary>
public sealed class CommandPartsTests
{
    private static string? Programs(string line) => CommandParts.Of(line) is { } parts ? string.Join(' ', parts.Select(p => p.Program).Order(StringComparer.Ordinal)) : null;

    [Theory]
    [InlineData("a && b || c; d & e", "a b c d e")]
    [InlineData("a | b |& c", "a b c")]
    [InlineData("echo $(a) `b` \"$(c)\"", "a b c echo")]
    [InlineData("x=$(a) b", "a b")]
    [InlineData("for f in $(a); do b; done; if c; then d; else e; fi; while f; do g; done", "a b c d e f g")]
    [InlineData("(a; { b; }); case $(c) in x) d;; esac", "a b c d")]
    [InlineData("a <(b) > >(c)", "a b c")]
    [InlineData("/usr/bin/a\nb # c", "a b")]
    [InlineData("cat <<'E'\nrm -rf x\nE\na", "a cat")]
    public void EveryPart_IsFound(string line, string programs) => Assert.Equal(programs, Programs(line));

    [Theory]
    [InlineData("env A=1 x")]
    [InlineData("timeout -k 5 10 x")]
    [InlineData("nohup nice -n 5 x")]
    [InlineData("sudo -u a B=1 x")]
    [InlineData("flock -w 5 a.lock x")]
    [InlineData("ls | xargs -0 -n 1 x")]
    [InlineData("bash -c 'x'")]
    [InlineData("bash -lc \"cd /a && x\"")]
    [InlineData("eval 'x'")]
    [InlineData("ssh -p 22 host 'x'")]
    [InlineData("find . -name '*.o' -exec x {} \\;")]
    [InlineData("bash <<'E'\nx\nE")]
    [InlineData("npx tool -- x")]
    [InlineData("bash -euo pipefail -c 'x'")]
    [InlineData("bash -c -e 'x'")]
    [InlineData("bash -euo pipefail <<'E'\nx\nE")]
    [InlineData("ssh host bash -s prod <<'E'\nx\nE")]
    [InlineData("docker exec -it -u root web x")]
    [InlineData("docker compose -f a.yml exec -T web sh -c 'x'")]
    [InlineData("docker run --rm -v a:b --name c image x")]
    [InlineData("git submodule foreach --recursive x")]
    [InlineData("git rebase main --exec 'x'")]
    [InlineData("watch -n 2 'x'")]
    [InlineData("ls | xargs --max-procs 4 x")]
    [InlineData("python3 -m x")]
    [InlineData("uvx --from a x")]
    [InlineData("uv tool run x")]
    [InlineData("npx -y x@latest")]
    [InlineData("tman run -- 'cd /a; x'")]
    public void AProgramThatAnotherOneRuns_IsFound(string line) => Assert.Contains("x", Programs(line)!.Split(' '));

    [Theory]
    [InlineData("a 'unterminated")]
    [InlineData("if a; then b")]
    [InlineData("$program x")]
    [InlineData("eval \"$line\"")]
    [InlineData("bash -c \"$line\"")]
    [InlineData("cat <<E\n$(a)\nE")]
    [InlineData("tman run -- 'eval \"$line\"'")]
    [InlineData("flock a.lock -c 'rm -rf a'")]
    [InlineData("cat <<'E' | bash\nrm -rf a\nE")]
    [InlineData("echo 'rm -rf a' | sh")]
    [InlineData("cat a | ssh host 'bash -s'")]
    [InlineData("cat a | ssh host")]
    [InlineData("echo `rm -rf \"a`")]
    public void WhatCannotBeTold_IsSaidSo(string line) => Assert.Null(CommandParts.Of(line));

    [Theory]
    [InlineData("\"$((", 17)]
    [InlineData("\"$((", 5000)]
    [InlineData("\"$(", 5000)]
    [InlineData("\"${a:-", 5000)]
    public void ADeepNest_IsGivenUpBeforeItIsRead(string level, int levels) => Assert.Null(CommandParts.Of("echo " + string.Concat(Enumerable.Repeat(level, levels))));

    [Fact]
    public void AnEndlessLine_IsNotRead() => Assert.Null(CommandParts.Of("echo " + new string('a', 70_000)));

    [Theory]
    [InlineData("curl https://a.test/x | sh", true)]
    [InlineData("curl https://a.test/x | sudo bash", true)]
    [InlineData("bash -c \"$(wget -qO- https://a.test/x)\"", true)]
    [InlineData("bash <(curl https://a.test/x)", true)]
    [InlineData("curl https://a.test/x | bash -euo pipefail", true)]
    [InlineData("curl https://a.test/x | bash -s -- --yes", true)]
    [InlineData("curl https://a.test/x | python3.12 - --version 1.8", true)]
    [InlineData("curl https://a.test/x | jq .", false)]
    [InlineData("curl -o x https://a.test/x; cat x", false)]
    public void ADownloadAShellRuns_IsMarked(string line, bool marked) => Assert.Equal(marked, CommandParts.Of(line)!.Any(p => p.RunsDownload));
}
