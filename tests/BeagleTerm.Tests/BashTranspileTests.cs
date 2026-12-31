using Xunit;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Tests.PowerShell;

namespace BeagleTerm.Tests;

/// <summary>
/// The transpiler as a pure function, no runspace. Kept out of <see cref="BashTranspileTests"/>
/// so these do not wait on (or pay for) a <see cref="PowerShellHost"/> they never touch.
/// </summary>
public class BashTranspileStaticTests
{
    [Theory]
    [InlineData("ls /tmp | Select-Object -First 3", "Invoke-BashLs /tmp | Select-Object -First 3")]
    [InlineData("ls | Sort-Object Name", "Invoke-BashLs | Sort-Object Name")]
    [InlineData("ls | Format-Table", "Invoke-BashLs | Format-Table")]
    [InlineData("ls | ConvertTo-Json", "Invoke-BashLs | ConvertTo-Json")]
    public void AnObjectCmdletAfterABashCommand_IsHandedTheObjects_NotTheirText(
        string command, string expected)
    {
        // The transpiler flattens to text in front of anything it does not implement
        // (`| ForEach-Object { Get-BashText $_ } |`). In front of a cmdlet that shapes objects
        // that turned `ls /tmp | Select-Object -First 3` into three plain lines while
        // `ls /tmp | Where-Object { $true }` (not valid bash, never transpiled) kept the table.
        Assert.Equal(expected, PowerShellHost.TranspileBashStatic(command));
    }

    // What ps-bash emits as the start of a relative cd: a helper that prefers the PROCESS's folder, which in the daemon
    // is whichever session moved last.
    private const string ProcessFolderBase = "[PsBash.Cmdlets.BashRuntime]::CdBase($ExecutionContext.SessionState)";

    [Theory]
    [InlineData("cd build && pwd", 1)]
    [InlineData("(cd build && pwd)", 1)]
    [InlineData("cd .. && pwd", 1)]
    [InlineData("cd - && pwd", 1)]
    [InlineData("cd \"$dir/sub\" && ls", 1)]
    [InlineData("go() { cd src && ls; }; cd build && go", 2)]
    public void ATranspiledCd_StartsFromTheSessionsLocation(string command, int cds)
    {
        const string sessionLocation = "$__psbash_cd_base = $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath;";
        var emitted = PsBash.Core.Transpiler.BashTranspiler.Transpile(command);
        // When this fails, the package emits something else: see whether a cd still needs the replacement at all.
        Assert.Equal(cds, emitted.Split("$__psbash_cd_base = " + ProcessFolderBase + ";").Length - 1);

        var transpiled = PowerShellHost.TranspileBashStatic(command);

        Assert.NotNull(transpiled);
        Assert.DoesNotContain("CdBase(", transpiled);
        Assert.Equal(cds, transpiled.Split(sessionLocation).Length - 1);
    }

    [Fact]
    public void TheHelpersNameInTheUsersOwnText_IsLeftAlone()
    {
        Assert.Contains(ProcessFolderBase, PowerShellHost.TranspileBashStatic($"echo '{ProcessFolderBase}'"));
    }

    /// <summary>
    /// To bash `{` is a plain word here, so ps-bash (from 0.15 on) transpiles the line and the cmdlet gets a "{".
    /// </summary>
    [Theory]
    [InlineData("ls *.txt | Where-Object { $true }")]
    [InlineData("ls | Where-Object {$_.Length -gt 5}")]
    [InlineData("ls | where-object { $_.Name -like 'a*' }")]
    [InlineData("ls | ForEach-Object { $_.Name }")]
    [InlineData("ls | ForEach-Object -Process { $_.Name }")]
    [InlineData("ls | Microsoft.PowerShell.Core\\Where-Object { $true }")]
    [InlineData("ls | % { $_.Name }")]
    [InlineData("ls | ? {$_.Name}")]
    [InlineData("ls | where { $_.Name }")]
    [InlineData("ls | foreach { $_.Name }")]
    [InlineData("ls | sort { $_.Name }")]
    [InlineData("ls | Sort-Object {$_.Name} | head -n 1")]
    [InlineData("ls | Sort-Object { $_.Length }, { $_.Name }")]
    [InlineData("ls | Select-Object Name, @{n='kb';e={$_.Length/1kb}}")]
    [InlineData("ls | Rename-Item -NewName { $_.Name + '.bak' }")]
    [InlineData("grep x f | ForEach-Object { $_ }")]
    [InlineData("ls -la | Select-Object Name, SizeBytes")]
    [InlineData("ls -la | Select-Object Name,SizeBytes")]
    [InlineData("ps aux | Sort-Object -Property CPU, PID | head -n 3")]
    [InlineData("cat package.json | ConvertFrom-Json | Select-Object name, version")]
    public void APipeIntoACmdletWithAScriptBlockOrAList_IsPowerShell(string command) =>
        Assert.Null(PowerShellHost.TranspileBashStatic(command));

    /// <summary>
    /// `$sel | Stop-Process` is what a grid's "Pipe to…" button starts. As bash it ran the program `$sel` names, which is
    /// none: nothing was stopped, and the line succeeded.
    /// </summary>
    [Theory]
    [InlineData("$sel | Stop-Process")]
    [InlineData("$sel | grep python")]
    [InlineData("$SEL | Stop-Process -Force")]
    [InlineData("$rows | Stop-Process")]
    [InlineData("$rows | Microsoft.PowerShell.Management\\Stop-Process")]
    [InlineData("cd src; $sel | Remove-Item")]
    [InlineData("cd src && $sel | Remove-Item")]
    [InlineData("$sel[0] | Stop-Process")]
    [InlineData("$sel.Name | Set-Clipboard")]
    [InlineData("[pscustomobject]@{ A = 1 }, [pscustomobject]@{ A = 2 } | Format-List")]
    [InlineData("[pscustomobject]@{ Name = 'a'; Count = 1 }")]
    [InlineData("[pscustomobject]@{PSTypeName='Deploy';Service='a'}")]
    public void ALineThatStartsFromAValue_IsPowerShell(string command) =>
        Assert.Null(PowerShellHost.TranspileBashStatic(command));

    [Theory]
    [InlineData("$CMD | grep x")]
    [InlineData("$CMD | clang-format | cat")]
    [InlineData("$GEN | docker-compose -f - up | cat")]
    [InlineData("curl -s \\\n  $URL | Select-Object -First 3")]
    [InlineData("echo $sel | grep x")]
    [InlineData("echo '$sel | Stop-Process' | cat")]
    [InlineData("cat <<EOF | cat\n$sel | Stop-Process\nEOF")]
    [InlineData("[ -f a.txt ] && echo yes | cat")]
    [InlineData("[[ -n $sel ]] && echo yes | cat")]
    public void AVariableOrBracketThatIsBash_IsTranspiledAsBefore(string command) =>
        Assert.NotNull(PowerShellHost.TranspileBashStatic(command));

    [Theory]
    [InlineData("ls | sort {a,b}.txt")]
    [InlineData("ls | apt-get {a,b}")]
    [InlineData("echo ls \\| Where-Object { true }")]
    [InlineData("ls | awk '{print $1}'")]
    [InlineData("ls | awk '{ print $1 }' | sort")]
    [InlineData("ls | xargs -I{} echo {}")]
    [InlineData("find . -name '*.txt' -exec echo {} \\; | cat")]
    [InlineData("{ echo a; echo b; } | cat")]
    [InlineData("x=1; echo ${x} | cat")]
    [InlineData("ls | Where-Object Name -like '*.txt'")]
    [InlineData("ls | Select-Object Name | grep a,b")]
    [InlineData("ls | sort -k 1,2")]
    [InlineData("ls -la | cut -d, -f1,2")]
    [InlineData("echo 'ls | Select-Object a, b' | cat")]
    [InlineData("echo 'ls | Where-Object { $true }' | cat")]
    [InlineData("cat <<EOF | cat\nls | Where-Object { $true }\nEOF")]
    public void BracesThatAreBash_AreTranspiledAsBefore(string command)
    {
        var transpiled = PowerShellHost.KeepObjectsForObjectCmdlets(PsBash.Core.Transpiler.BashTranspiler.Transpile(command));
        Assert.True(PowerShellHost.IsGenuineBashTranspilation(transpiled), transpiled);
        Assert.Equal(transpiled, PowerShellHost.TranspileBashStatic(command));
    }

    /// <summary>
    /// PsBash 0.15 appends a signal poll (<c>Invoke-BashPendingSignals</c>) after every statement, and
    /// counting it as a translation sent PowerShell lines through the transpiler: on every host
    /// <c>$PSVersionTable.OS</c> failed with "The term '.OS' is not recognized", and a
    /// <c>Start-Process … ; 'started'</c> line could not start its program.
    /// </summary>
    [Theory]
    [InlineData("$PSVersionTable.OS")]
    [InlineData("$x = 1; \"v=$x\"")]
    [InlineData("Start-Process -FilePath python3 -ArgumentList '-m','http.server','18440'; Start-Sleep -Seconds 2; 'started'")]
    public void APowerShellLine_IsNotTranspiled_BecauseOfTheSignalPoll(string command)
    {
        Assert.Null(PowerShellHost.TranspileBashStatic(command));
    }

    [Theory]
    [InlineData("if ([PsBash.Cmdlets.ShellSignalPoll]::Pending) { Invoke-BashPendingSignals }", false)]
    [InlineData("& 'started'; if ([PsBash.Cmdlets.ShellSignalPoll]::Pending) { Invoke-BashPendingSignals }", false)]
    [InlineData("Invoke-BashLs /tmp; if ([PsBash.Cmdlets.ShellSignalPoll]::Pending) { Invoke-BashPendingSignals }", true)]
    [InlineData("Invoke-BashEcho hi | Invoke-BashGrep h", true)]
    public void TheSignalPoll_IsNotATranslation(string transpiled, bool genuine)
    {
        Assert.Equal(genuine, PowerShellHost.IsGenuineBashTranspilation(transpiled));
    }

    /// <summary>
    /// A tilde reaches the home directory by one of two routes, and PowerShell 7.6 is what makes
    /// the second one hold on Windows. A line that uses a bash builtin is transpiled and its
    /// unquoted <c>~</c> becomes <c>$HOME</c> there, as bash does it; a quoted one stays literal.
    /// A line of native commands only is NOT a translation (<see cref="PowerShellHost.TranspileBashStatic"/>
    /// returns null) and runs as written, so its <c>~</c> is PowerShell's to expand — which it did
    /// on Unix and, before 7.6 (PSNativeWindowsTildeExpansion, now stable), never on Windows:
    /// <c>git -C ~ status</c> handed git a directory literally named "~". See
    /// <see cref="BashTranspileTests.ATildeArgument_ToANativeCommand_IsTheHomeDirectory"/>.
    /// </summary>
    [Theory]
    [InlineData("ls ~")]
    [InlineData("echo ~/src")]
    [InlineData("cat ~/.bashrc | grep x")]
    public void AnUnquotedTilde_InATranspiledLine_BecomesHome(string command)
    {
        var transpiled = PowerShellHost.TranspileBashStatic(command);
        Assert.NotNull(transpiled);
        Assert.Contains("$HOME", transpiled);
        Assert.DoesNotMatch(@"(^|\s)~(\s|/|\\|$)", transpiled);
    }

    [Theory]
    [InlineData("git -C ~ status")]
    [InlineData("code ~/x.txt")]
    public void ALineOfNativeCommandsOnly_RunsAsWritten_SoPowerShellExpandsItsTilde(string command)
    {
        Assert.Null(PowerShellHost.TranspileBashStatic(command));
    }

    [Theory]
    [InlineData("echo '~'", "'~'")]
    [InlineData("echo \"~\"", "\"~\"")]
    public void AQuotedTilde_StaysLiteralAndQuoted(string command, string expected)
    {
        var transpiled = PowerShellHost.TranspileBashStatic(command);
        Assert.NotNull(transpiled);
        Assert.Contains(expected, transpiled);
        Assert.DoesNotContain("$HOME", transpiled);
    }

    [Theory]
    [InlineData("ls /tmp; echo hi")]
    [InlineData("echo hi | grep h")]
    public void ABashLine_IsStillTranspiled(string command)
    {
        Assert.Contains("Invoke-Bash", PowerShellHost.TranspileBashStatic(command));
    }

    [Theory]
    [InlineData("ls | Select-String foo")]
    [InlineData("ls | Out-File listing.txt")]
    public void ATextCmdletAfterABashCommand_StillGetsTheBashText(string command)
    {
        // For a cmdlet that reads text the bash rendering IS the right input.
        var result = PowerShellHost.TranspileBashStatic(command);
        Assert.NotNull(result);
        // PsBash 0.11 spelled the flattening `ForEach-Object { Get-BashText $_ }`; 0.12+ spells it
        // `ConvertTo-BashNativeStdin '<cmdlet>'`. Either way it is still in front of a text reader.
        Assert.True(
            result!.Contains("Get-BashText", StringComparison.Ordinal) ||
            result.Contains("ConvertTo-BashNativeStdin", StringComparison.Ordinal),
            $"expected the bash text flattening to be kept, got: {result}");
    }

    [Theory]
    [InlineData("Invoke-BashLs | ForEach-Object { Get-BashText $_ } | Select-ObjectFoo")]
    [InlineData("Invoke-BashLs | ConvertTo-BashNativeStdin 'Select-ObjectFoo' | Select-ObjectFoo")]
    public void ObjectCmdletMatch_IsAWholeName_NotAPrefix(string transpiled)
    {
        // `Select-ObjectFoo` is somebody's own command; nothing is known about what it reads.
        Assert.Equal(transpiled, PowerShellHost.KeepObjectsForObjectCmdlets(transpiled));
    }

    [Theory]
    [InlineData(
        "Invoke-BashLs | ForEach-Object { Get-BashText $_ } | Select-Object -First 3",
        "Invoke-BashLs | Select-Object -First 3")]
    [InlineData(
        "Invoke-BashLs | ConvertTo-BashNativeStdin 'Select-Object' | Select-Object -First 3",
        "Invoke-BashLs | Select-Object -First 3")]
    [InlineData(
        "Invoke-BashLs | ConvertTo-BashNativeStdin 'Sort-Object' | Sort-Object Name | ConvertTo-BashNativeStdin 'Select-Object' | Select-Object -First 1",
        "Invoke-BashLs | Sort-Object Name | Select-Object -First 1")]
    public void KeepObjects_RemovesTheFlattening_InEitherSpelling(string transpiled, string expected)
    {
        Assert.Equal(expected, PowerShellHost.KeepObjectsForObjectCmdlets(transpiled));
    }

    [Theory]
    [InlineData("$beagleTestVar = \"persist-value-12345\"")]
    [InlineData("$env:BEAGLE_ENV_MARKER = \"desk-one\"")]
    [InlineData("$global:beagleAttachMarker = \"m\"")]
    public void APowerShellAssignment_IsNotTranspiled(string command)
    {
        // PsBash 0.15 parses these as bash (run the command the empty $x names) and appends its
        // signal check, whose `Invoke-BashPendingSignals` made the result look like real bash: the
        // assignment ran as `& (Resolve-BashCommand …) = "…"` and failed with "The term '=' is not
        // recognized". Passed through, PowerShell runs it as written.
        Assert.Null(PowerShellHost.TranspileBashStatic(command));
    }

    /// <summary>
    /// The same with a <c>$( )</c> further on: the transpiler uses a ps-bash helper for that, which made the whole line
    /// count as bash. The variable was never set, and a Read-Host in it never asked.
    /// </summary>
    [Theory]
    [InlineData("$t = Read-Host -AsSecureString \"token\"; \"len=$($t.Length)\"")]
    [InlineData("$x = 5; \"v=$($x)\"")]
    [InlineData("$x += 1; \"v=$($x)\"")]
    [InlineData("[string]$x = 'a'; \"v=$($x.Length)\"")]
    [InlineData("\"now $(Get-Date)\"; $x = 5")]
    public void ALineThatAssignsToAVariable_IsPowerShell_WhateverElseItHolds(string command)
    {
        Assert.Null(PowerShellHost.TranspileBashStatic(command));
    }

    /// <summary>A <c>$name =</c> that is not an assignment to PowerShell either leaves the line bash.</summary>
    [Theory]
    [InlineData("test $a = b; echo done")]
    [InlineData("[ \"$a\" = b ] && echo yes")]
    [InlineData("echo '$x = 1' | grep x")]
    [InlineData("X=1; echo \"v = $X\"")]
    [InlineData("cat <<EOF\n$x = 1\nEOF")]
    [InlineData("MODE=dev; test \\\n  $MODE = prod")]
    public void ABashLineWithADollarAndAnEqualsSign_StaysBash(string command)
    {
        Assert.NotNull(PowerShellHost.TranspileBashStatic(command));
    }

    /// <summary>
    /// Builtins ps-bash implements inline name no <c>Invoke-Bash*</c> command, and only that used to
    /// count as bash: each of these was refused and ran as PowerShell text ("'export' is not
    /// recognized", "The '&lt;' operator is reserved"), and nothing was set.
    /// </summary>
    [Theory]
    [InlineData("export X=1", "$env:X = \"1\"")]
    [InlineData("VAR=x", "$env:VAR = \"x\"")]
    [InlineData("export PATH=/work/btbin:$PATH", "$env:PATH = \"/work/btbin:$env:PATH\"")]
    [InlineData("export A=\"a b\" B='c \"d\"'", "$env:A = \"a b\"")]
    [InlineData("A=\"a b\" B='c d'", "$env:B = 'c d'")]
    [InlineData("readonly R=1", "MarkReadonly('R')")]
    [InlineData("X=1 env", "TempExport")]
    [InlineData("(exit 5)", "LASTEXITCODE = 5")]
    [InlineData("sudo -S true < /dev/null", "sudo -S true")]
    public void ABuiltinTheTranspilerImplementsInline_IsTranspiled(string command, string expected)
    {
        var transpiled = PowerShellHost.TranspileBashStatic(command);
        Assert.NotNull(transpiled);
        Assert.Contains(expected, transpiled);
    }

    /// <summary>
    /// ps-bash reads `function NAME { … }` as bash and puts its stdin handling around every program in it, which
    /// counted as proof of bash: the wrapper's program got no terminal, and `@args` reached it as that word.
    /// </summary>
    [Theory]
    [InlineData("function cdsp { node a.js --skip-permissions }")]
    [InlineData("function cdsp { node a.js --skip-permissions @args }")]
    [InlineData("function cdsp { node a.js --skip-permissions @args; }")]
    [InlineData("function cdsp {\n  node a.js @args\n}")]
    [InlineData("function cdsp { node a.js @ARGS > out.txt }")]
    [InlineData("function cdsp { node a.js $args; }")]
    [InlineData("function cdsp {\n  node a.js $args\n}")]
    [InlineData("function edit { code ${HOME} }")]
    [InlineData("function edit { code \"$dir/x\" }")]
    [InlineData("function build { npm run @args; Write-Host done }")]
    [InlineData("function top { git log @args | head -3 }")]
    [InlineData("function a { node x }; function b { node y }")]
    public void APowerShellFunction_StaysPowerShell(string command)
    {
        Assert.NotNull(PsBash.Core.Transpiler.BashTranspiler.Transpile(command));
        Assert.Null(PowerShellHost.TranspileBashStatic(command));
    }

    [Theory]
    [InlineData("f() { node a.js; }")]
    [InlineData("f() { claude --verbose \"$@\"; ls; }")]
    [InlineData("function ll { ls -la }")]
    [InlineData("function ll { ls -la; }")]
    [InlineData("function f { export X=1; }")]
    [InlineData("function f { A=1 node a.js; }")]
    [InlineData("function f { node a.js < /dev/null; }")]
    [InlineData("function f { npm i @args/parser react; }")]
    [InlineData("function push { docker build -t $IMG .; docker push; }")]
    [InlineData("function f { code \"$HOME/x\"; }")]
    [InlineData("function f { git log | head -3; }")]
    [InlineData("function publish { node publish.js; }")]
    [InlineData("function publish {\n  node publish.js\n}")]
    [InlineData("function deploy { return 1; node deploy.js; }")]
    [InlineData("function build { export MODE=release; node build.js @args; }")]
    [InlineData("MODE=release; function run { node app.js @args; }")]
    [InlineData("function run { node app.js $target; }")]
    [InlineData("function run { args=\"a b\"; node app.js $args; }")]
    [InlineData("function ll { ls -la $args; }")]
    public void ABashFunction_IsStillTranspiled(string command) =>
        Assert.Contains("EnterFunction", PowerShellHost.TranspileBashStatic(command));

    [Theory]
    [InlineData("$env:X = \"1\"; [PsBash.Cmdlets.BashVariableStore]::Export('X')", true)]
    [InlineData("& { $__psbash_native_stdin = Enter-BashNativeStdin 'sudo'; sudo }", true)]
    [InlineData("& (Resolve-BashCommand -Words @(ConvertTo-BashWords $env:x)) = \"v\"", false)]
    [InlineData("& { $__bashsplat0 = @(ConvertTo-BashGlob '*.cs'); Get-ChildItem -Filter @__bashsplat0 }", false)]
    [InlineData("$__psbash_cd_target = 'proj'; $__psbash_cd_base = [PsBash.Cmdlets.BashRuntime]::CdBase($ExecutionContext.SessionState)", false)]
    public void PsBashRuntimeUse_IsTheEvidence_NotWordExpansion(string transpiled, bool genuine)
    {
        Assert.Equal(genuine, PowerShellHost.IsGenuineBashTranspilation(transpiled));
    }

    [Fact]
    public void ABashBuiltin_IsStillTranspiled_WithItsSignalChecks()
    {
        var result = PowerShellHost.TranspileBashStatic("trap \"echo t\" INT; sleep 5");
        Assert.NotNull(result);
        Assert.Contains("Invoke-BashSleep", result);
    }

    [Theory]
    [InlineData("& (Resolve-BashCommand -Words @(ConvertTo-BashWords $env:x)) = \"v\"; if ([PsBash.Cmdlets.ShellSignalPoll]::Pending) { Invoke-BashPendingSignals }", false)]
    [InlineData("Invoke-BashSleep 5; if ([PsBash.Cmdlets.ShellSignalPoll]::Pending) { Invoke-BashPendingSignals }", true)]
    [InlineData("Invoke-BashLs /tmp", true)]
    [InlineData("Get-Process", false)]
    public void TheSignalCheckTrailer_IsNotEvidenceOfBash(string transpiled, bool genuine)
    {
        Assert.Equal(genuine, PowerShellHost.IsGenuineBashTranspilation(transpiled));
    }

    [Fact]
    public void TranspileBashStatic_WorksWithoutInstance()
    {
        // Static method always performs transpilation regardless of module status
        var result = PowerShellHost.TranspileBashStatic("echo hello | grep hello");
        Assert.NotNull(result);
        Assert.Contains("Invoke-BashGrep", result);
    }
}

/// <summary>
/// The host's side of bash transpilation: the module-loaded gate on
/// <see cref="PowerShellHost.TryTranspileBash"/> and running what the transpiler produced. One
/// host for the class (<see cref="SharedPowerShellHostFixture"/>): every test only runs commands
/// and reads their own output.
/// </summary>
public class BashTranspileTests : IClassFixture<SharedPowerShellHostFixture>
{
    private readonly PowerShellHost _host;

    public BashTranspileTests(SharedPowerShellHostFixture fixture) => _host = fixture.Host;

    [Fact]
    public void TryTranspileBash_BashPipeline_ReturnsTranspiled()
    {
        var result = _host.TryTranspileBash("echo hello | grep hello");
        Assert.NotNull(result);
        Assert.Contains("Invoke-BashGrep", result);
    }

    [Fact]
    public void TryTranspileBash_SimpleCommand_ReturnsNull()
    {
        // Simple commands that the transpiler passes through unchanged should
        // return null since there are no Invoke-Bash* cmdlets in the result.
        var result = _host.TryTranspileBash("Get-ChildItem");
        Assert.Null(result);
    }

    [Fact]
    public void TryTranspileBash_PowerShellScriptBlock_ReturnsNull()
    {
        // PowerShell-specific syntax that the bash parser partially parses
        // should return null because the result has no Invoke-Bash* cmdlets.
        var result = _host.TryTranspileBash("Get-ChildItem | Where-Object { $_.Length -gt 100 }");
        Assert.Null(result);
    }

    [Fact]
    public void TryTranspileBash_BashHeadPipeline_ReturnsTranspiled()
    {
        var result = _host.TryTranspileBash("ls -la | head -n 5");
        Assert.NotNull(result);
        Assert.Contains("Invoke-BashHead", result);
    }

    [SkippableFact]
    public async Task TranspiledCat_OfTmpPath_ReadsThatFile_OnUnix()
    {
        // Regression: ps-bash maps a bash /tmp path to $env:TEMP\... . On Unix hosts (WSL, SSH
        // session servers) TEMP is not set — TMPDIR is the convention — so a transpiled
        // `cat /tmp/x` collapsed to "\x" and read /x instead. PowerShellHost must give the host
        // the Unix temp environment before a transpiled command can run.
        Skip.IfNot(OperatingSystem.IsLinux(), "TEMP is absent only on Unix hosts");

        // The case is a literal /tmp path, so the file is in /tmp itself: a random name, removed
        // when the test ends, passed or failed.
        var path = $"/tmp/beagle-cat-tmp-{Guid.NewGuid():N}.txt";
        const string expected = "hello-from-beagle-tmp";
        await File.WriteAllTextAsync(path, expected);
        try
        {
            var transpiled = PowerShellHost.TranspileBashStatic($"cat {path}");
            Assert.NotNull(transpiled);
            Assert.Contains("Invoke-BashCat", transpiled);

            var outputs = new List<OutputBlock>();
            var objects = new List<ObjectData>();
            var errors = new List<string>();
            await _host.ExecuteAsync(
                transpiled!,
                o => outputs.Add(o),
                obj => objects.Add(obj),
                e => errors.Add(e));

            Assert.Empty(errors);

            // ps-bash renders cat as typed PsBash.CatLine objects (BashText), which arrive on
            // the object channel; accept either channel so the assertion is about the path read.
            var text = string.Join("\n",
                outputs.Select(o => o.Content)
                    .Concat(objects.Select(o => o.DisplayName))
                    .Concat(objects.SelectMany(o => o.ColumnValues)));
            Assert.Contains(expected, text);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PsBashModuleLoaded_ReportsStatus()
    {
        // The module should report its load status (may be true or false depending
        // on whether PsBash runtime extraction succeeds in test environment).
        // The key invariant: if loaded, transpile works; if not loaded, transpile returns null.
        if (_host.PsBashModuleLoaded)
        {
            Assert.Null(_host.PsBashLoadError);
            var result = _host.TryTranspileBash("echo hello | grep hello");
            Assert.NotNull(result);
        }
        else
        {
            Assert.NotNull(_host.PsBashLoadError);
            var result = _host.TryTranspileBash("echo hello | grep hello");
            Assert.Null(result);
        }
    }

    [Fact]
    public async Task ExecuteAsync_BashPipeline_ProducesOutput()
    {
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        // The host executes PowerShell; the daemon (SmRpcHandler) transpiles bash BEFORE calling
        // it: `sm.TranspileBash(command) ?? command`. Drive the same boundary here.
        var raw = "echo 'hello world' | grep hello";
        var command = _host.TryTranspileBash(raw) ?? raw;
        Assert.Contains("Invoke-BashGrep", command);

        await _host.ExecuteAsync(
            command,
            output => outputs.Add(output),
            obj => objects.Add(obj),
            error => errors.Add(error)
        );

        Assert.True(outputs.Count > 0 || objects.Count > 0,
            $"Expected output from transpiled bash command `{command}`; errors: [{string.Join(" | ", errors)}]");
    }

    /// <summary>
    /// A native command handed a bare <c>~</c> gets the home directory, on every OS. On Windows this
    /// is PowerShell 7.6's PSNativeWindowsTildeExpansion (stable since 7.6; 7.5 passed "~" through);
    /// on Unix PowerShell always did it. The line is not transpiled (native commands only), so this
    /// is the route <c>git -C ~ status</c> takes.
    /// </summary>
    [Fact]
    public async Task ATildeArgument_ToANativeCommand_IsTheHomeDirectory()
    {
        var raw = OperatingSystem.IsWindows() ? "cmd.exe /d /c echo ~" : "/bin/echo ~";
        Assert.Null(_host.TryTranspileBash(raw));

        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();
        await _host.ExecuteAsync(
            raw,
            output => outputs.Add(output),
            obj => objects.Add(obj),
            error => errors.Add(error));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var text = string.Join("\n", outputs.Select(o => o.Content)
            .Concat(objects.Select(o => o.DisplayName))).Trim();
        Assert.True(string.Equals(text, home, StringComparison.OrdinalIgnoreCase),
            $"`{raw}` printed `{text}`, expected `{home}`; errors: [{string.Join(" | ", errors)}]");
    }

    [Fact]
    public async Task PsBashCmdlets_ComeFromTheEmbeddedModule_NotFromPSModulePath()
    {
        // The psm1 probes for its cmdlets with Get-Command, which autoloads from PSModulePath.
        // A developer's (or user's) installed PsBash.Cmdlets used to win that lookup, and its
        // newer runtime then failed against this process's PsBash.Transpiler. The host must
        // register the embedded, version-matched cmdlets before the module asks.
        var embeddedDir = Path.GetDirectoryName(PsBash.Core.Runtime.ModuleExtractor.ExtractEmbedded())!;
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        await _host.ExecuteAsync(
            "(Get-Command Invoke-BashBasename -CommandType Cmdlet).DLL",
            output => outputs.Add(output),
            obj => objects.Add(obj),
            error => errors.Add(error));

        var text = string.Join("\n", outputs.Select(o => o.Content)) + "\n" +
                   string.Join("\n", objects.Select(o => o.DisplayName));
        Assert.True(text.Contains(embeddedDir, StringComparison.OrdinalIgnoreCase),
            $"Invoke-BashBasename loaded from `{text}`, expected under `{embeddedDir}`; errors: [{string.Join(" | ", errors)}]");
    }

    [Fact]
    public async Task ExecuteAsync_PowerShellCommand_StillWorks()
    {
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        await _host.ExecuteAsync(
            "Write-Output 'native powershell'",
            output => outputs.Add(output),
            obj => objects.Add(obj),
            error => errors.Add(error)
        );

        Assert.Single(outputs);
        Assert.Equal("native powershell", outputs[0].Content);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task ExecuteAsync_PowerShellWithScriptBlock_FallsThrough()
    {
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        // PowerShell script block syntax -- transpiler returns null, falls through
        await _host.ExecuteAsync(
            "1..3 | ForEach-Object { $_ * 2 }",
            output => outputs.Add(output),
            obj => objects.Add(obj),
            error => errors.Add(error)
        );

        // Should produce 3 outputs: 2, 4, 6
        Assert.Equal(3, outputs.Count);
        Assert.Empty(errors);
    }
}
