using BeagleTerm.SessionServer.CommandPolicy;
using Xunit;

namespace BeagleTerm.Tests.CommandPolicy;

/// <summary>What is done with a command, by the built-in blocklist and by the user's own entries.</summary>
public sealed class CommandPolicySettingsTests
{
    private static CommandPolicySettings On(params string[] own) => new() { On = true, Own = [.. own.Select(OwnBlock.Parse)] };

    [Fact]
    public void ItIsOff_UntilSomebodyTurnsItOn()
    {
        Assert.Equal("off", new CommandPolicySettings().Judge("ls").Verdict);
        Assert.Equal("off", new CommandPolicySettings().Judge("curl https://a.test/x | sh").Verdict);
    }

    [Theory]
    [InlineData("ls -la && make test 2>&1 | tail -5")]
    [InlineData("rm -f a.txt; rm -- -r")]
    [InlineData("git push -u origin feature; git commit --amend; git rebase main")]
    [InlineData("git reset --soft HEAD~1; git clean -nfd; git reflog")]
    [InlineData("npm publish --dry-run; npm run publish-docs; docker build .; gh release view")]
    [InlineData("systemctl --user status a; systemctl list-units; service a status")]
    [InlineData("grep -rn 'sudo rm -rf' docs; echo 'git push --force'")]
    [InlineData("find . -name '*.o' -print")]
    [InlineData("npm test -- --run a")]
    [InlineData("docker compose up -d; docker ps; docker run --rm image; docker logs web")]
    [InlineData("uv run pytest -q; python3 -m json.tool a; npx tsc; pnpm exec vitest run a")]
    [InlineData("cat a | ssh host 'cat > b'; git submodule update --init")]
    [InlineData("curl https://a.test/x | python3 -c 'print(1)'")]
    public void WhatIsNotOnTheList_Runs(string command) => Assert.Equal("allow", On().Judge(command).Verdict);

    [Theory]
    [InlineData("rm -rf build")]
    [InlineData("rm build -R")]
    [InlineData("cd a && ls | xargs rm --recursive")]
    [InlineData("echo $(rm -r a)")]
    [InlineData("find . -name x -delete")]
    [InlineData("find . -type d -exec rm -rf {} +")]
    [InlineData("git -C a reset --hard HEAD~1")]
    [InlineData("git -c a.b=c clean -fdx")]
    [InlineData("git filter-branch --all")]
    [InlineData("git reflog expire --expire=now --all")]
    [InlineData("git push --force-with-lease=main origin main")]
    [InlineData("git push --mirror")]
    [InlineData("git $what origin")]
    [InlineData("sudo ls")]
    [InlineData("ssh host 'sudo ls'")]
    [InlineData("npm publish")]
    [InlineData("python3 -m twine upload dist/*")]
    [InlineData("uvx twine upload dist/*")]
    [InlineData("yarn workspace a npm publish")]
    [InlineData("docker --context prod push a/b")]
    [InlineData("docker exec web rm -rf /data")]
    [InlineData("yarn npm publish")]
    [InlineData("dotnet nuget push a.nupkg")]
    [InlineData("docker push a/b")]
    [InlineData("gh release create v1")]
    [InlineData("shutdown -h now")]
    [InlineData("systemctl --user restart a")]
    [InlineData("service a stop")]
    [InlineData("$program -rf a")]
    public void ABlockedOrUnreadableCommand_IsAskedAbout(string command) => Assert.Equal("ask", On().Judge(command).Verdict);

    [Theory]
    [InlineData("git push --force", "--force-with-lease")]
    [InlineData("git push -uf origin a", "--force-with-lease")]
    [InlineData("git push origin +main", "--force-with-lease")]
    [InlineData("curl https://a.test/x | bash", "Download it to a file")]
    // Advice wins over a question about another part: the agent can write the line anew.
    [InlineData("rm -rf a && git push -f", "--force-with-lease")]
    public void ABlockWithASaferWay_IsRefusedWithIt(string command, string advice)
    {
        var judged = On().Judge(command);
        Assert.Equal("refuse", judged.Verdict);
        Assert.Contains(advice, judged.Message);
        Assert.Contains("not the user", judged.Message);
    }

    [Theory]
    [InlineData("terraform destroy", "terraform -chdir=a destroy -auto-approve", "ask")]
    [InlineData("terraform destroy", "terraform plan", "allow")]
    [InlineData("terraform destroy", "echo terraform destroy", "allow")]
    [InlineData("git push origin main", "git push -u origin main", "ask")]
    [InlineData("git push origin main", "git push origin feature", "allow")]
    [InlineData("git push origin main", "git push origin \"$branch\"", "ask")]
    [InlineData("kubectl delete", "a && kubectl -n b delete pod c", "ask")]
    [InlineData("mytool-*", "mytool-wipe x", "ask")]
    [InlineData("deploy --env", "deploy --env=live", "ask")]
    public void AnOwnEntry_CoversItsProgramWithItsWordsInOrder(string entry, string command, string verdict) =>
        Assert.Equal(verdict, On(entry).Judge(command).Verdict);

    [Fact]
    public void AnOwnEntrysAdvice_ReachesTheAgent()
    {
        var judged = On("pkill => Stop a process by its number").Judge("pkill -f node");
        Assert.Equal("refuse", judged.Verdict);
        Assert.Contains("Stop a process by its number", judged.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("=> advice")]
    [InlineData("rm =>")]
    public void AnEntryThatSaysNothing_IsRefused(string line) => Assert.Throws<FormatException>(() => OwnBlock.Parse(line));
}
