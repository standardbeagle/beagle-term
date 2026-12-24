using System.ComponentModel;
using System.Management.Automation;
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
    [InlineData(Disabled, ExecutionPolicy.Restricted)]
    [InlineData(Unsigned, ExecutionPolicy.AllSigned)]
    public void AGroupPolicy_IsTheAdministrators_AndNoWayAroundItIsOffered(string message, ExecutionPolicy policy)
    {
        var said = Said(Refused(message), Set(ExecutionPolicyScope.MachinePolicy, policy));
        Assert.StartsWith("Your organization's Group Policy", said);
        Assert.Contains("only your administrator can change it", said);
        Assert.DoesNotContain("Set-ExecutionPolicy", said);
        Assert.DoesNotContain("Unblock-File", said);
    }

    [Fact]
    public void ScriptsTurnedOff_ByNobody_IsWindowsDefault() =>
        Assert.StartsWith("Windows' own default", Said(Refused(Disabled), ScriptPolicyScopes.Unknown));

    [Fact]
    public void AScriptInALinuxFolder_IsOfferedTheNameWindowsTrusts()
    {
        var said = Said(Refused(@"File \\wsl.localhost\Ubuntu\home\me\a.ps1 cannot be loaded. The file is not digitally signed."),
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
