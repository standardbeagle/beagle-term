using System.ComponentModel;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Security;
using BeagleTerm.Policy;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Utilities;
using Microsoft.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.Policy;

/// <summary>What Windows or a company's rule refused is said in plain words, and nothing is started another way.</summary>
public class WindowsBlockTests
{
    private const string Unsigned = @"File C:\it's\get.ps1 cannot be loaded. The file C:\it's\get.ps1 is not digitally signed. You cannot run this script on the current system.";
    private const string Disabled = @"File C:\get.ps1 cannot be loaded because running scripts is disabled on this system.";

    private const string UnsignedInLinux = @"File \\wsl.localhost\Ubuntu\home\me\a.ps1 cannot be loaded. The file \\wsl.localhost\Ubuntu\home\me\a.ps1 is not digitally signed.";
    private const string Tampered = @"File C:\get.ps1 cannot be loaded. The contents of file C:\get.ps1 might have been changed by an unauthorized user or process, because the hash of the file does not match the hash stored in the digital signature.";

    private static ErrorRecord Refused(string message, string id = "UnauthorizedAccess") =>
        new(new PSSecurityException(message), id, ErrorCategory.SecurityError, null);

    private static ScriptPolicyScopes Set(ExecutionPolicyScope scope, ExecutionPolicy policy) =>
        new([(ExecutionPolicyScope.MachinePolicy, scope == ExecutionPolicyScope.MachinePolicy ? policy : ExecutionPolicy.Undefined), (scope, policy)]);

    private static string Said(ErrorRecord error, ScriptPolicyScopes scopes, bool downloaded = false) =>
        PowerShellBlock.Explain(error, () => scopes, _ => downloaded)!;

    [Theory]
    [InlineData(1260, "AppLocker")]
    [InlineData(4551, "App Control")]
    [InlineData(4556, "bad reputation")]
    [InlineData(4582, "not allowed")]
    [InlineData(225, "antivirus")]
    public void ABlockedStart_SaysTheRule_WhatStillWorks_AndTheNumber(int code, string rule)
    {
        // As Porta.Pty wraps it on Windows, and as CommandLog hands it on.
        var ex = CommandLog.StartFault(@"C:\tools\node.exe", ["SECRET"], new InvalidOperationException("Could not start", new Win32Exception(code)))!;
        var blocked = Assert.IsType<ProgramBlockedException>(SpawnCommandResolver.TranslateStartFailure(ex, @"C:\tools\node.exe"));
        Assert.Equal(("blocked", code), (blocked.Reason, blocked.Code));
        Assert.Contains("node.exe", blocked.Message);
        Assert.Contains(rule, blocked.Message);
        Assert.Contains("keep working", blocked.Message);
        Assert.Contains($"error {code}", blocked.Message);
        Assert.DoesNotContain("SECRET", $"{blocked.Message} {blocked}");
        Assert.DoesNotContain(@"C:\tools", blocked.Message);
    }

    /// <summary>Windows' code for a file operation is in the HResult: a virus found while the program's files are copied.</summary>
    [Fact]
    public void AFileRefusedWhileItIsCopied_IsABlockToo()
    {
        Assert.Equal(225, WindowsBlock.CodeOf(new InvalidOperationException("x", new IOException("x", unchecked((int)0x800700E1)))));
        Assert.Null(WindowsBlock.CodeOf(new IOException("in use", unchecked((int)0x80070020))));
        // Not Windows' numbering: on Linux it is an errno.
        Assert.Null(WindowsBlock.CodeOf(new IOException("x", 225)));
        Assert.Contains("antivirus", PtyHostTrouble.Explain(new IOException("x", unchecked((int)0x800700E1)), 1));
    }

    [Fact]
    public void TheTerminalHostsRefusal_IsReadFromItsText_AndAnyOtherIsNot()
    {
        string Host(int code) => CommandLog.StartFault("node", null, new Win32Exception(code))!.Message;
        Assert.Equal(4551, ProgramBlockedException.From("node", new PtyHostRequestException(Host(4551)))!.Code);
        Assert.Null(ProgramBlockedException.From("node", new PtyHostRequestException(Host(2))));
        Assert.Null(ProgramBlockedException.From("node", new PtyHostRequestException("unknown op 'spawn'")));
        // Only the host's own text is read this way.
        Assert.Null(ProgramBlockedException.From("node", new InvalidOperationException("x (error 4551)")));
    }

    [Fact]
    public void AccessDenied_IsNotCalledARule() => Assert.Null(WindowsBlock.CodeOf(new Win32Exception(5)));

    [Fact]
    public void ADownloadedScript_IsNamedAsThat_WithTheCommandThatTrustsIt()
    {
        var said = Said(Refused(Unsigned), Set(ExecutionPolicyScope.CurrentUser, ExecutionPolicy.RemoteSigned), downloaded: true);
        Assert.StartsWith("The PowerShell setting of your account", said);
        Assert.Contains("marked this file as downloaded", said);
        Assert.EndsWith(@"Unblock-File -LiteralPath 'C:\it''s\get.ps1'", said);
    }

    [Theory]
    [InlineData(ExecutionPolicyScope.LocalMachine, "for everyone on this computer", "-Scope CurrentUser")]
    [InlineData(ExecutionPolicyScope.Process, "of this session", "-Scope Process")]
    public void ScriptsTurnedOff_SaysWhoDidIt_AndHowToAllowThem(ExecutionPolicyScope scope, string who, string how)
    {
        var said = Said(Refused(Disabled), Set(scope, ExecutionPolicy.Restricted));
        Assert.Contains(who, said);
        Assert.EndsWith(how, said);
    }

    [Theory]
    [InlineData(Disabled, ExecutionPolicy.Restricted, false)]
    [InlineData(Unsigned, ExecutionPolicy.AllSigned, false)]
    [InlineData(Unsigned, ExecutionPolicy.RemoteSigned, true)]
    [InlineData(UnsignedInLinux, ExecutionPolicy.RemoteSigned, false)]
    [InlineData(Tampered, ExecutionPolicy.AllSigned, false)]
    public void AGroupPolicy_IsTheAdministrators_AndNoWayAroundItIsOffered(string message, ExecutionPolicy policy, bool downloaded)
    {
        var said = Said(Refused(message), Set(ExecutionPolicyScope.MachinePolicy, policy), downloaded);
        Assert.StartsWith("Your organization's Group Policy", said);
        Assert.Contains("only your administrator can change it", said);
        AssertNoWayOut(said);
    }

    private static void AssertNoWayOut(string said)
    {
        Assert.DoesNotContain("Set-ExecutionPolicy", said);
        Assert.DoesNotContain("Unblock-File", said);
        Assert.DoesNotContain(@"\\wsl$", said);
    }

    [Theory]
    [InlineData(Tampered)]
    [InlineData(@"File C:\get.ps1 cannot be loaded. File C:\get.ps1 is signed but the signer is not trusted on this system..")]
    [InlineData(@"File C:\get.ps1 is published by CN=Someone. This publisher is explicitly not trusted on your system. The script will not run on the system.")]
    public void ASignatureThatIsNotAccepted_IsNotCalledMissing_AndTheScriptIsNotHelpedToRun(string message)
    {
        var said = Said(Refused(message), Set(ExecutionPolicyScope.CurrentUser, ExecutionPolicy.RemoteSigned), downloaded: true);
        Assert.Contains("signature was not accepted", said);
        AssertNoWayOut(said);
    }

    [Fact]
    public void ARefusalInAnotherLanguage_SaysNothingAboutTheFile()
    {
        const string german = @"Die Datei ""C:\get.ps1"" kann nicht geladen werden, da die Ausführung von Skripts auf diesem System deaktiviert ist.";
        var said = Said(new RemotingErrorRecord(Refused(german), new("server", Guid.Empty)), Set(ExecutionPolicyScope.CurrentUser, ExecutionPolicy.RemoteSigned));
        Assert.StartsWith("The PowerShell setting of the other computer doesn't let this script run", said);
        Assert.DoesNotContain("signature", said);
        Assert.DoesNotContain("signed", said);
    }

    [Fact]
    public void AnotherComputersRefusal_DoesNotGuessWhoSetIt()
    {
        var error = new RemotingErrorRecord(Refused(Disabled), new("server", Guid.Empty));
        var said = Said(error, Set(ExecutionPolicyScope.CurrentUser, ExecutionPolicy.RemoteSigned));
        Assert.StartsWith("The PowerShell setting of the other computer", said);
        Assert.Contains("Get-ExecutionPolicy -List, run there", said);
        AssertNoWayOut(said);
    }

    [Theory]
    [InlineData(@"File C:\get.ps1 cannot be loaded because its content could not be read.")]
    [InlineData(@"File C:\get.ps1 cannot be loaded because you opted not to run this software now.")]
    public void WhatPowerShellSaysPlainlyItself_IsLeftAlone(string message) =>
        Assert.Null(PowerShellBlock.Explain(Refused(message), () => ScriptPolicyScopes.Unknown, _ => false));

    [Fact]
    public void ScriptsTurnedOff_ByNobody_IsWindowsDefault() =>
        Assert.StartsWith("Windows' own default", Said(Refused(Disabled), ScriptPolicyScopes.Unknown));

    [Fact]
    public void AScriptInALinuxFolder_IsOfferedTheNameWindowsTrusts()
    {
        var said = Said(Refused(UnsignedInLinux),
            Set(ExecutionPolicyScope.CurrentUser, ExecutionPolicy.RemoteSigned));
        Assert.EndsWith(@"\\wsl$\Ubuntu\home\me\a.ps1", said);
    }

    [Fact]
    public void LimitedMode_Antivirus_AndABlockedProgramInACommand_AreSaid()
    {
        Assert.Contains("Constrained Language Mode", Said(new(new PSNotSupportedException(), "MethodInvocationNotSupportedInConstrainedLanguage", ErrorCategory.InvalidOperation, null), ScriptPolicyScopes.Unknown));
        Assert.Contains("antivirus", Said(new(new ParseException("x"), "ScriptContainedMaliciousContent", ErrorCategory.ParserError, null), ScriptPolicyScopes.Unknown));
        Assert.Contains("AppLocker", Said(new(new ApplicationFailedException("x", new Win32Exception(1260)), "NativeCommandFailed", ErrorCategory.ResourceUnavailable, null), ScriptPolicyScopes.Unknown));
    }

    [Fact]
    public void AnOrdinaryError_IsLeftAlone_AndNoPolicyIsRead()
    {
        ScriptPolicyScopes Never() => throw new InvalidOperationException("read for nothing");
        foreach (var error in new ErrorRecord[]
        {
            new(new ItemNotFoundException("no such file"), "PathNotFound", ErrorCategory.ObjectNotFound, null),
            new(new UnauthorizedAccessException("Access to the path is denied"), "UnauthorizedAccess,Get-Item", ErrorCategory.PermissionDenied, null),
        })
            Assert.Null(PowerShellBlock.Explain(error, Never, _ => false));
    }
}
