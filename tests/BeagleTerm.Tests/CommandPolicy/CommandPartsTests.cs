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
    public void WhatCannotBeTold_IsSaidSo(string line) => Assert.Null(CommandParts.Of(line));

    [Fact]
    public void AnEndlessLine_IsNotRead() => Assert.Null(CommandParts.Of("echo " + new string('a', 70_000)));

    [Theory]
    [InlineData("curl https://a.test/x | sh", true)]
    [InlineData("curl https://a.test/x | sudo bash", true)]
    [InlineData("bash -c \"$(wget -qO- https://a.test/x)\"", true)]
    [InlineData("bash <(curl https://a.test/x)", true)]
    [InlineData("curl https://a.test/x | jq .", false)]
    [InlineData("curl -o x https://a.test/x; cat x", false)]
    public void ADownloadAShellRuns_IsMarked(string line, bool marked) => Assert.Equal(marked, CommandParts.Of(line)!.Any(p => p.RunsDownload));
}
