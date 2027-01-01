using System.Collections.Concurrent;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Prompts;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// The session runspace's host UI (<see cref="BeagleHost"/>): every prompting command reaches the turn's answerer, a
/// cancel stops the pipeline, and a turn with no answerer fails at once with a message saying why. Before it, each of
/// these failed with "the host program or the command type does not support user interaction".
/// </summary>
[Collection("PsRunspaceSerial")]
public class ConsolePromptHostTests : IClassFixture<SharedPowerShellHostFixture>
{
    private readonly PowerShellHost _host;

    public ConsolePromptHostTests(SharedPowerShellHostFixture fixture) => _host = fixture.Host;

    private sealed class FakeAnswerer(Func<ConsolePromptRequest, CancellationToken, Task<ConsolePromptAnswer>> answer)
        : IConsolePromptHandler
    {
        public ConcurrentQueue<ConsolePromptRequest> Asked { get; } = new();

        public Task<ConsolePromptAnswer> AskAsync(ConsolePromptRequest request, CancellationToken cancellationToken)
        {
            Asked.Enqueue(request);
            return answer(request, cancellationToken);
        }

        public static FakeAnswerer With(Func<ConsolePromptRequest, ConsolePromptAnswer> answer) =>
            new((r, _) => Task.FromResult(answer(r)));
    }

    private static ConsolePromptAnswer Values(params (string Name, string Value)[] values) =>
        new(values.ToDictionary(v => v.Name, v => v.Value));

    private async Task<(List<string> Out, List<string> Err)> Run(string command, IConsolePromptHandler? prompts,
        CancellationToken ct = default)
    {
        var output = new List<string>();
        var errors = new List<string>();
        await _host.ExecuteAsync(command, o => { lock (output) output.Add(o.Content); }, o => { lock (output) output.Add(o.DisplayName); },
            e => { lock (errors) errors.Add(e); }, ct, prompts: prompts).WaitAsync(TestTimeouts.Hang);
        return (output, errors);
    }

    /// <summary>PowerShell says what -WhatIf would do to the host alone, on no stream: it was lost, and the line read as "no output".</summary>
    [Fact]
    public async Task WhatIf_SaysWhatItWouldDo()
    {
        var (output, errors) = await Run("New-Item -Path whatif-probe-1, whatif-probe-2 -ItemType Directory -WhatIf", null);

        Assert.Empty(errors);
        Assert.Single(output, o => o.Contains("whatif-probe-1"));
        Assert.Single(output, o => o.Contains("whatif-probe-2"));
    }

    /// <summary>Write-Host reaches the information stream AND the host: shown once.</summary>
    [Theory]
    [InlineData("Write-Host 'said once'")]
    [InlineData("Write-Host 'said once' -ForegroundColor Red")]
    [InlineData("Write-Host 'said once' -NoNewline")]
    [InlineData("Write-Information 'said once' -InformationAction Continue")]
    public async Task TextOnTheInformationStream_IsShownOnce(string command)
    {
        var (output, _) = await Run(command, null);
        Assert.Single(output, "said once");
    }

    [Fact]
    public async Task HostText_AfterTheSameWriteHost_IsShownToo()
    {
        var (output, _) = await Run("Write-Host 'twice'; $Host.UI.WriteLine('twice')", null);
        Assert.Equal(2, output.Count(o => o == "twice"));
    }

    [Fact]
    public async Task ReadHost_WithPrompt_IsAnsweredAndReturned()
    {
        var answerer = FakeAnswerer.With(r => Values((r.Fields[0].Name, "Ada")));
        var (output, errors) = await Run("$n = Read-Host 'name'; \"hello $n\"", answerer);

        Assert.Empty(errors);
        Assert.Contains("hello Ada", output);
        var asked = Assert.Single(answerer.Asked);
        Assert.Equal(ConsolePromptKind.Fields, asked.Kind);
        var field = Assert.Single(asked.Fields);
        Assert.Equal("name", field.Label);
        Assert.False(field.Secure);
    }

    [Fact]
    public async Task ReadHost_WithoutPrompt_ReadsALine()
    {
        var answerer = FakeAnswerer.With(_ => Values(("", "plain line")));
        var (output, errors) = await Run("$x = Read-Host; \"got $x\"", answerer);
        Assert.Empty(errors);
        Assert.Contains("got plain line", output);
    }

    /// <summary>The user's script: a SecureString the script turns back into text itself.</summary>
    [Fact]
    public async Task ReadHost_AsSecureString_IsMaskedAndArrivesAsSecureString()
    {
        var answerer = FakeAnswerer.With(r => Values((r.Fields[0].Name, "s3cret-value")));
        var (output, errors) = await Run(
            "$t = Read-Host -AsSecureString 'token'; $t.GetType().Name; [Net.NetworkCredential]::new('', $t).Password", answerer);

        Assert.Empty(errors);
        Assert.Contains("SecureString", output);
        Assert.Contains("s3cret-value", output);
        var field = Assert.Single(Assert.Single(answerer.Asked).Fields);
        Assert.True(field.Secure);
        Assert.Equal("token", field.Label);
    }

    [Fact]
    public async Task ReadHost_AsSecureString_WithoutPrompt_UsesReadLineAsSecureString()
    {
        var answerer = FakeAnswerer.With(_ => Values(("", "abc")));
        var (output, errors) = await Run("$t = Read-Host -AsSecureString; $t.Length", answerer);
        Assert.Empty(errors);
        Assert.Contains("3", output);
        Assert.True(Assert.Single(Assert.Single(answerer.Asked).Fields).Secure);
    }

    [Fact]
    public async Task ReadHost_MaskInput_IsMaskedAndReturnsText()
    {
        var answerer = FakeAnswerer.With(r => Values((r.Fields[0].Name, "hidden")));
        var (output, errors) = await Run("$m = Read-Host -MaskInput 'pin'; \"len=$($m.Length) type=$($m.GetType().Name)\"", answerer);
        Assert.Empty(errors);
        Assert.Contains("len=6 type=String", output);
        Assert.True(Assert.Single(Assert.Single(answerer.Asked).Fields).Secure);
    }

    [Fact]
    public async Task GetCredential_AsksUserAndPassword()
    {
        var answerer = FakeAnswerer.With(_ => Values(
            (BeagleHostUserInterface.CredentialUserField, "alice"),
            (BeagleHostUserInterface.CredentialPasswordField, "pw")));
        var (output, errors) = await Run(
            "$c = Get-Credential -Message 'sign in'; $c.UserName; $c.GetNetworkCredential().Password", answerer);

        Assert.Empty(errors);
        Assert.Contains("alice", output);
        Assert.Contains("pw", output);
        var asked = Assert.Single(answerer.Asked);
        Assert.Equal(ConsolePromptKind.Credential, asked.Kind);
        Assert.Contains(asked.Fields, f => f.Secure && f.Name == BeagleHostUserInterface.CredentialPasswordField);
    }

    [Fact]
    public async Task PromptForCredential_KeepsTheGivenUserWhenNoneIsTyped()
    {
        var answerer = FakeAnswerer.With(_ => Values((BeagleHostUserInterface.CredentialPasswordField, "pw")));
        var (output, errors) = await Run(
            "$c = $Host.UI.PromptForCredential('cap', 'msg', 'bob', ''); $c.UserName", answerer);
        Assert.Empty(errors);
        Assert.Contains("bob", output);
        var asked = Assert.Single(answerer.Asked);
        Assert.Equal("cap", asked.Caption);
        Assert.Equal("bob", asked.Fields.Single(f => f.Name == BeagleHostUserInterface.CredentialUserField).DefaultValue);
    }

    [Fact]
    public async Task HostPrompt_AsksEveryField()
    {
        var answerer = FakeAnswerer.With(_ => Values(("Name", "n1"), ("Secret", "s1")));
        var (output, errors) = await Run(
            "$f = [System.Collections.ObjectModel.Collection[System.Management.Automation.Host.FieldDescription]]::new(); " +
            "$a = [System.Management.Automation.Host.FieldDescription]::new('Name'); $f.Add($a); " +
            "$b = [System.Management.Automation.Host.FieldDescription]::new('Secret'); $b.SetParameterType([securestring]); $f.Add($b); " +
            "$r = $Host.UI.Prompt('Caption', 'Message', $f); $r['Name']; $r['Secret'].GetType().Name", answerer);

        Assert.Empty(errors);
        Assert.Contains("n1", output);
        Assert.Contains("SecureString", output);
        var asked = Assert.Single(answerer.Asked);
        Assert.Equal(2, asked.Fields.Count);
        Assert.False(asked.Fields[0].Secure);
        Assert.True(asked.Fields[1].Secure);
    }

    [Fact]
    public async Task PromptForChoice_ReturnsThePickedIndex()
    {
        var answerer = FakeAnswerer.With(_ => ConsolePromptAnswer.ForChoices(1));
        var (output, errors) = await Run(
            "$c = [System.Management.Automation.Host.ChoiceDescription[]]@('&Yes', '&No'); " +
            "\"picked=$($Host.UI.PromptForChoice('Title', 'Sure?', $c, 0))\"", answerer);
        Assert.Empty(errors);
        Assert.Contains("picked=1", output);
        var asked = Assert.Single(answerer.Asked);
        Assert.Equal(ConsolePromptKind.Choice, asked.Kind);
        Assert.Equal(["&Yes", "&No"], asked.Choices!.Select(c => c.Label));
        Assert.Equal([0], asked.DefaultChoices!);
    }

    /// <summary><c>-Confirm</c> is a ShouldProcess question: "No" skips the action and the command goes on.</summary>
    [Fact]
    public async Task Confirm_AsksAndHonoursNo()
    {
        var answerer = FakeAnswerer.With(r =>
            ConsolePromptAnswer.ForChoices(r.Choices!.Select((c, i) => (c, i)).First(x => x.c.Label.Contains("No")).i));
        var (output, errors) = await Run(
            "function Do-It { [CmdletBinding(SupportsShouldProcess)] param() if ($PSCmdlet.ShouldProcess('target')) { 'did it' } }; " +
            "Do-It -Confirm; 'after'", answerer);
        Assert.Empty(errors);
        Assert.DoesNotContain("did it", output);
        Assert.Contains("after", output);
        Assert.Equal(ConsolePromptKind.Choice, Assert.Single(answerer.Asked).Kind);
    }

    /// <summary>A cancel at the prompt stops the whole pipeline: nothing after it runs.</summary>
    [Fact]
    public async Task Cancel_StopsThePipeline()
    {
        using var cts = new CancellationTokenSource();
        var answerer = new FakeAnswerer(async (_, ct) =>
        {
            // The daemon's cancel: the execution's token, which the prompt's wait observes.
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        var output = new List<string>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.ExecuteAsync(
            "$t = Read-Host 'token'; 'after'", o => output.Add(o.Content), _ => { }, _ => { }, cts.Token, prompts: answerer)
            .WaitAsync(TestTimeouts.Hang));
        Assert.DoesNotContain("after", output);
    }

    /// <summary>Headless callers (ps.execute, MCP powershell_exec): no answerer, so a prompt fails at once and says why.</summary>
    [Fact]
    public async Task NoAnswerer_FailsAtOnceWithAClearMessage()
    {
        var (output, errors) = await Run("$t = Read-Host 'token'; 'after'", prompts: null);
        Assert.Contains(errors, e => e.Contains("not run from a BeagleTerm console block"));
        // A statement error, as before: the script goes on, and it did not wait for anyone.
        Assert.Contains("after", output);
    }

    /// <summary>The answerer belongs to one turn: a later command without one cannot be answered by it.</summary>
    [Fact]
    public async Task Answerer_EndsWithItsTurn()
    {
        var answerer = FakeAnswerer.With(_ => Values(("", "x")));
        await Run("Read-Host", answerer);
        Assert.False(_host.PromptUI.CanPrompt);
        var (_, errors) = await Run("Read-Host", prompts: null);
        Assert.Contains(errors, e => e.Contains("not run from a BeagleTerm console block"));
        Assert.Single(answerer.Asked);
    }

    /// <summary>A host with a UI must not print what the streams already carry.</summary>
    [Fact]
    public async Task WriteHost_IsNotDuplicatedByTheHostUI()
    {
        var (output, errors) = await Run("Write-Host 'once-only'; Write-Warning 'warned'", prompts: null);
        Assert.Empty(errors);
        Assert.Single(output, o => o.Contains("once-only"));
        Assert.Single(output, o => o.Contains("warned"));
    }
}
