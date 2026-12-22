using BeagleTerm.SessionServer.Work;
using Xunit;

namespace BeagleTerm.Tests.Work;

public sealed class WorkFindingsTests
{
    private const string EsLint = """
        /srv/shop/src/a.ts
          3:7  error  'x' is assigned a value but never used  no-unused-vars

        ✖ 3 problems (3 errors, 0 warnings)
        """;

    private const string GoTests = """
        --- FAIL: TestCart (0.00s)
        --- FAIL: TestTotal (0.00s)
        FAIL
        """;

    [Fact]
    public void Tests_that_failed_are_counted_from_the_tools_own_summary() =>
        Assert.Equal(new WorkFindings(2, 0), WorkFindings.Read("uv run pytest -q", "..F..F\n===== 2 failed, 30 passed in 1.24s =====\n", cut: false));

    [Fact]
    public void A_linters_errors_are_counted() =>
        Assert.Equal(new WorkFindings(0, 3), WorkFindings.Read("npx eslint src", EsLint, cut: false));

    [Fact]
    public void Lines_are_counted_only_when_all_of_them_are_there()
    {
        Assert.Equal(new WorkFindings(2, 0), WorkFindings.Read("go test ./...", GoTests, cut: false));
        Assert.Null(WorkFindings.Read("go test ./...", GoTests, cut: true));
        Assert.Null(WorkFindings.Read("go test ./...", GoTests + new string('\n', WorkFindings.MaxOutputChars), cut: false));
        // A summary holds the whole count however much is missing in front of it.
        Assert.Equal(new WorkFindings(0, 3), WorkFindings.Read("npx eslint src", EsLint, cut: true));
    }

    [Theory]
    [InlineData("./import.sh", "2 failed, 3 passed")]
    [InlineData("pytest", "===== 30 passed in 1.24s =====")]
    [InlineData("", "2 failed")]
    [InlineData(null, "2 failed")]
    public void Nothing_is_said_of_a_command_that_is_no_check_or_found_nothing(string? command, string output) =>
        Assert.Null(WorkFindings.Read(command, output, cut: false));
}
