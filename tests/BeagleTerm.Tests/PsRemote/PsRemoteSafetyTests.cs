using System.Management.Automation;
using System.Management.Automation.Remoting;
using System.Management.Automation.Runspaces;
using System.Security;
using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PsRemote;
using Xunit;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>
/// What a remoting session refuses to run, what it says about a failure, and that a credential
/// reaches neither a client nor a log line.
/// </summary>
public class PsRemoteSafetyTests
{
    private static PsRemoteTransportConfig Wsman(string extra = "") =>
        (PsRemoteTransportConfig)TransportConfig.Parse("psremote://ops@srv01?transport=wsman" + extra)!;

    // ---- No terminal over PSRP ------------------------------------------------------------------

    [Theory]
    [InlineData("vim notes.txt")]
    [InlineData("htop")]
    [InlineData("less /var/log/syslog")]
    [InlineData("ssh other-host")]
    [InlineData("python")]
    [InlineData("bash")]
    [InlineData("pwsh -NoExit")]
    [InlineData("\"C:\\Program Files\\Vim\\vim.exe\" x")]
    [InlineData("nano.exe file")]
    public void InteractiveProgram_IsRefused_NamingTheWayToRunIt(string command)
    {
        var refusal = PsRemoteTerminalPolicy.RefusalFor(command, "srv01");
        Assert.NotNull(refusal);
        Assert.Contains("needs a terminal", refusal);
        Assert.Contains("srv01", refusal);
        Assert.Contains("workspace://srv01", refusal);
    }

    [Theory]
    [InlineData("Get-Process | Select-Object -First 3")]
    [InlineData("ipconfig /all")]
    [InlineData("git status")]
    [InlineData("hostname")]
    [InlineData("python -c \"print(1)\"")]
    [InlineData("bash -c 'uname -a'")]
    [InlineData("cmd /c dir")]
    [InlineData("pwsh -NoProfile -Command Get-Date")]
    [InlineData("")]
    public void NonInteractiveCommand_RunsInTheRunspace(string command)
    {
        Assert.Null(PsRemoteTerminalPolicy.RefusalFor(command, "srv01"));
    }

    [Theory]
    [InlineData("vim notes.txt", "vim", "notes.txt")]
    [InlineData("vim 'my notes.txt' +12", "vim", "my notes.txt", "+12")]
    [InlineData(@"nano C:\work\a.txt", "nano", @"C:\work\a.txt")]
    [InlineData("pwsh -NoExit", "pwsh", "-NoExit")]
    [InlineData("cmd /k", "cmd", "/k")]
    public void AProgramThatNeedsATerminal_IsNamedWithItsWords(string line, params string[] argv) =>
        Assert.Equal(argv, PsRemoteTerminalPolicy.TerminalArgvFor(line));

    /// <summary>Without a shell between the line and the program, each of these would reach it as text.</summary>
    [Theory]
    [InlineData("vim $HOME/x")]
    [InlineData("vim \"$HOME/x\"")]
    [InlineData("vim (Get-Item x)")]
    [InlineData("vim x | Out-Null")]
    [InlineData("vim x; Get-Date")]
    [InlineData("vim x > out.txt")]
    [InlineData("vim x &")]
    [InlineData("vim 'x")]
    [InlineData("git status")]
    [InlineData("")]
    public void EveryOtherLine_RunsInTheSession(string line) => Assert.Null(PsRemoteTerminalPolicy.TerminalArgvFor(line));

    /// <summary>Where a terminal is possible the refusal says how to get it, not that there is none.</summary>
    [Fact]
    public void ALineThatIsMoreThanOneProgram_IsToldHowItGetsATerminal()
    {
        var refusal = PsRemoteTerminalPolicy.RefusalFor("vim x | Out-Null", "srv01")!;
        Assert.Contains("stands alone on the line", refusal);
        Assert.DoesNotContain("stands alone", PsRemoteTerminalPolicy.RefusalFor("vim x", "srv01", explicitTerminal: true)!);
    }

    [Fact]
    public void AnExplicitTerminal_IsAlwaysRefused()
    {
        var refusal = PsRemoteTerminalPolicy.RefusalFor("hostname", "srv01", explicitTerminal: true);
        Assert.NotNull(refusal);
        Assert.Contains("'hostname'", refusal);
    }

    [Theory]
    [InlineData("", "FullLanguage", false, 26100, null)]
    [InlineData("", "FullLanguage", false, 17763, null)]
    [InlineData("", "FullLanguage", false, null, null)] // unknown is not held against the host
    [InlineData("", null, false, 26100, null)]
    [InlineData("", "ConstrainedLanguage", false, 26100, PsRemoteTerminalObstacle.LimitedLanguage)]
    [InlineData("&configuration=Corp.Jea", "NoLanguage", true, 26100, PsRemoteTerminalObstacle.CommandsOnly)]
    [InlineData("", "Restricted", true, null, PsRemoteTerminalObstacle.CommandsOnly)]
    [InlineData("", "FullLanguage", false, 14393, PsRemoteTerminalObstacle.WindowsTooOld)]
    public void WhatTheHostItselfRulesOut_IsNamed(string options, string? language, bool commandsOnly, int? build,
        PsRemoteTerminalObstacle? expected)
    {
        var block = PsRemoteTerminalBlock.For(Wsman(options), language, commandsOnly, build);
        Assert.Equal(expected, block?.Obstacle);
        if (block is null) return;
        Assert.Contains("srv01", block.Sentence);
        Assert.Contains("go on working", block.Sentence);
        if (options.Length > 0) Assert.Contains("endpoint Corp.Jea", block.Sentence);
    }

    [Fact]
    public void RemotingOverSsh_IsAnObstacleOfItsOwn_WhateverTheHostAllows()
    {
        var ssh = (PsRemoteTransportConfig)TransportConfig.Parse("psremote://ops@srv01?transport=ssh")!;
        Assert.Equal(PsRemoteTerminalObstacle.SshTransport,
            PsRemoteTerminalBlock.For(ssh, "FullLanguage", false, 26100)?.Obstacle);
    }

    [Fact]
    public void ARefusal_SaysWhatTheHostRulesOut_AndStillNamesTheWayToRunIt()
    {
        var block = PsRemoteTerminalBlock.For(Wsman(), "ConstrainedLanguage", false, 26100)!;
        foreach (var refusal in new[]
                 {
                     PsRemoteTerminalPolicy.RefusalFor("vim x", "srv01", block: block),
                     PsRemoteTerminalPolicy.RefusalFor("hostname", "srv01", explicitTerminal: true, block),
                 })
        {
            Assert.Contains("needs a terminal", refusal);
            Assert.Contains(block.Sentence, refusal);
            Assert.EndsWith("An SSH session to the same host (workspace://srv01) has a terminal.", refusal);
        }
        // A block is about terminals only: what needs none still runs.
        Assert.Null(PsRemoteTerminalPolicy.RefusalFor("ipconfig /all", "srv01", block: block));
    }

    [Theory]
    [InlineData("10.0.17763.1", null, 17763)]                      // Windows PowerShell 5.1
    [InlineData(null, "Microsoft Windows 10.0.26100", 26100)]      // PowerShell 7
    [InlineData(null, "Ubuntu 24.04.1 LTS", null)]
    [InlineData("not a version", null, null)]
    [InlineData(null, null, null)]
    public void TheWindowsBuild_IsReadFromEitherEdition(string? buildVersion, string? os, int? expected) =>
        Assert.Equal(expected, PsRemoteTerminalBlock.WindowsBuild(buildVersion, os));

    [Fact]
    public void Refusal_ReachesTheClientVerbatim()
    {
        // The exec fault describer passes a PsRemoteException's own (composed) text through, and
        // nothing else's: a remoting transport fault gets fixed text, never the SDK's.
        var refusal = PsRemoteTerminalPolicy.RefusalFor("vim x", "srv01")!;
        Assert.Equal(refusal, PsRpcHandler.DescribeExecFault("sm.exec",
            new PsRemoteException(PsRemoteFailure.Unsupported, refusal)));
        var transport = PsRpcHandler.DescribeExecFault("sm.exec",
            new PSRemotingTransportException("Connecting to remote server srv01 failed: WinRM cannot complete " +
                "the operation for user CORP\\ops with password hunter2"));
        Assert.Equal(PsRpcHandler.RemoteLinkLost, transport);
        Assert.DoesNotContain("hunter2", transport);
    }

    // ---- WSMan needs Windows ----------------------------------------------------------------------

    [Fact]
    public void Wsman_OnANonWindowsDaemon_IsRefusedByName()
    {
        if (OperatingSystem.IsWindows())
        {
            // On Windows it builds, with certificate validation on unless opted out.
            var info = Assert.IsType<WSManConnectionInfo>(PsRemoteConnector.BuildConnectionInfo(Wsman("&ssl=1"), null));
            Assert.False(info.SkipCACheck);
            Assert.False(info.SkipCNCheck);
            Assert.False(info.SkipRevocationCheck);
            Assert.Equal(5986, info.Port);
            Assert.Equal(86_400_000, info.IdleTimeout); // a day unless the connection says otherwise
            Assert.Equal(PsRemoteConnector.ShellUriPrefix + "Microsoft.PowerShell", info.ShellUri);
            return;
        }
        var ex = Assert.Throws<PsRemoteException>(() => PsRemoteConnector.BuildConnectionInfo(Wsman(), null));
        Assert.Equal(PsRemoteFailure.Unsupported, ex.Reason);
        Assert.Contains("Windows", ex.Message);
        Assert.Contains("transport=ssh", ex.Message);
    }

    [Fact]
    public void Wsman_InsecureOptIns_AndEndpoint_ReachTheConnectionInfo()
    {
        if (!OperatingSystem.IsWindows()) return; // WSManConnectionInfo is a Windows client
        var info = Assert.IsType<WSManConnectionInfo>(PsRemoteConnector.BuildConnectionInfo(
            Wsman("&ssl=1&skipca=1&skipcn=1&configuration=JEA.Ops&auth=kerberos&opentimeout=12&operationtimeout=34&idletimeout=7200&proxy=none"), null));
        Assert.True(info.SkipCACheck);
        Assert.True(info.SkipCNCheck);
        Assert.False(info.SkipRevocationCheck);
        Assert.Equal(PsRemoteConnector.ShellUriPrefix + "JEA.Ops", info.ShellUri);
        Assert.Equal(AuthenticationMechanism.Kerberos, info.AuthenticationMechanism);
        Assert.Equal(12_000, info.OpenTimeout);
        Assert.Equal(34_000, info.OperationTimeout);
        Assert.Equal(7_200_000, info.IdleTimeout);
        Assert.Equal(ProxyAccessType.NoProxyServer, info.ProxyAccessType);
    }

    [Fact]
    public void Ssh_BuildsAnSshConnection_ToTheSubsystem()
    {
        var c = (PsRemoteTransportConfig)TransportConfig.Parse("psremote://alice@srv:2222?transport=ssh&keyfile=%2Fwork%2Fk")!;
        var info = Assert.IsType<SSHConnectionInfo>(PsRemoteConnector.BuildConnectionInfo(c, null));
        Assert.Equal("alice", info.UserName);
        Assert.Equal("srv", info.ComputerName);
        Assert.Equal(2222, info.Port);
        Assert.Equal("/work/k", info.KeyFilePath);
        Assert.Equal("powershell", info.Subsystem);
    }

    // ---- Failure classification never quotes the SDK or a password -------------------------------

    [Theory]
    [InlineData("Access is denied.", PsRemoteFailure.AuthFailed)]
    [InlineData("The server certificate on the destination computer (srv01:5986) has the following errors: The SSL certificate is signed by an unknown certificate authority.", PsRemoteFailure.CertificateRejected)]
    [InlineData("The WS-Management service cannot process the request. Cannot find the JEA.Ops session configuration in the WSMan: drive", PsRemoteFailure.EndpointUnavailable)]
    [InlineData("WinRM cannot complete the operation. Verify that the specified computer name is valid", PsRemoteFailure.HostUnreachable)]
    [InlineData("The operation has timed out.", PsRemoteFailure.Timeout)]
    public void Wsman_FailuresAreClassified(string sdkMessage, PsRemoteFailure expected)
    {
        var ex = PsRemoteConnector.Classify(new PSRemotingTransportException(sdkMessage), Wsman("&ssl=1"), null);
        Assert.Equal(expected, ex.Reason);
        Assert.Contains("srv01", ex.Message);
        // The SDK's text is the detail for the log, never the message for the client.
        Assert.DoesNotContain(sdkMessage, ex.Message);
        Assert.Contains(sdkMessage, ex.Detail);
    }

    [Theory]
    [InlineData("subsystem request failed on channel 0", PsRemoteFailure.SubsystemMissing)]
    [InlineData("Host key verification failed.", PsRemoteFailure.HostKeyRejected)]
    [InlineData("alice@srv: Permission denied (publickey).", PsRemoteFailure.AuthFailed)]
    [InlineData("ssh: connect to host srv port 22: Connection refused", PsRemoteFailure.HostUnreachable)]
    public void Ssh_FailuresAreClassified(string sdkMessage, PsRemoteFailure expected)
    {
        var c = (PsRemoteTransportConfig)TransportConfig.Parse("psremote://alice@srv?transport=ssh")!;
        var ex = PsRemoteConnector.Classify(new PSRemotingTransportException(sdkMessage), c, null);
        Assert.Equal(expected, ex.Reason);
        Assert.DoesNotContain(sdkMessage, ex.Message);
    }

    [Fact]
    public void Password_NeverReachesTheMessage_AndIsRedactedFromTheDetail()
    {
        const string password = "C0rrect-Horse-Battery!";
        var credential = new PSCredential("CORP\\ops", Secure(password));
        var sdk = new PSRemotingTransportException($"Logon failure: unknown user name or bad password ({password})");

        var ex = PsRemoteConnector.Classify(sdk, Wsman(), credential);

        Assert.Equal(PsRemoteFailure.AuthFailed, ex.Reason);
        Assert.DoesNotContain(password, ex.Message);
        Assert.DoesNotContain(password, ex.Detail);
        Assert.Contains("***", ex.Detail);
        // And what a client is sent for it is that composed message.
        Assert.DoesNotContain(password, PsRpcHandler.DescribeExecFault("sm.exec", ex));
    }

    // The SDK's text on a Windows 11 box whose user signed in with a Microsoft account + PIN.
    private const string NoLogonSession =
        "Connecting to remote server localhost failed with the following error message : WinRM cannot process the " +
        "request. The following error with errorcode 0x8009030e occurred while using Negotiate authentication: A " +
        "specified logon session does not exist. It may already have been terminated. Possible causes are: -The user " +
        "name or password specified are invalid.";

    [Fact]
    public void DefaultCredentials_WindowsDoesNotHave_AreNotReportedAsRefused()
    {
        var ex = PsRemoteConnector.Classify(new PSRemotingTransportException(NoLogonSession), Wsman(), null);

        Assert.Equal(PsRemoteFailure.AuthFailed, ex.Reason);
        Assert.Contains("no credentials for the signed-in user", ex.Message);
        Assert.Contains("credential=prompt", ex.Message);
        Assert.DoesNotContain("refused", ex.Message);
    }

    [Fact]
    public void AnExplicitCredential_IsNamedInTheRefusal_NotTheSignedInUser()
    {
        var credential = new PSCredential("bt-test", Secure("x"));

        var ex = PsRemoteConnector.Classify(new PSRemotingTransportException(NoLogonSession.Replace("8009030e", "8009030d")),
            Wsman(), credential);

        Assert.Equal(PsRemoteFailure.AuthFailed, ex.Reason);
        Assert.Contains("refused the credentials for bt-test", ex.Message);
    }

    [Fact]
    public void Redact_LeavesTextWithoutACredentialAlone()
    {
        Assert.Equal("plain", PsRemoteConnector.Redact("plain", null));
        Assert.Null(PsRemoteConnector.Redact(null, new PSCredential("u", Secure("p"))));
    }

    // ---- Credentials at connect ---------------------------------------------------------------

    [Fact]
    public void Credential_Default_IsNone()
    {
        var handler = new SmRpcHandler(new SessionManagerRegistry());
        Assert.Null(handler.ResolveCredential(Wsman(), null));
    }

    [Fact]
    public void Credential_Prompt_WithoutOne_AsksForIt_WithoutEchoingAnything()
    {
        var handler = new SmRpcHandler(new SessionManagerRegistry());
        var ex = Assert.Throws<PsRemoteException>(() => handler.ResolveCredential(Wsman("&credential=prompt"), null));
        Assert.Equal(PsRemoteFailure.CredentialRequired, ex.Reason);
        Assert.Contains("ops", ex.Message);
        Assert.Contains("srv01", ex.Message);
    }

    [Fact]
    public void Credential_Prompt_IsTakenFromTheRequest_AsASecureString()
    {
        var handler = new SmRpcHandler(new SessionManagerRegistry());
        using var doc = JsonDocument.Parse("""{"password":"s3cret"}""");
        var credential = handler.ResolveCredential(Wsman("&credential=prompt"), doc.RootElement)!;
        Assert.Equal("ops", credential.UserName);
        Assert.Equal("s3cret", credential.GetNetworkCredential().Password);
    }

    [Fact]
    public void Credential_Secret_ComesFromTheVault_ForThisHostsKeysOnly()
    {
        var asked = new List<(string Name, IReadOnlyList<string> Keys)>();
        var handler = new SmRpcHandler(new SessionManagerRegistry())
        {
            RemoteSecret = (name, keys) => { asked.Add((name, keys)); return name == "OPS_PW" ? "vault-value" : null; },
        };

        var credential = handler.ResolveCredential(Wsman("&credential=secret:OPS_PW"), null)!;
        Assert.Equal("vault-value", credential.GetNetworkCredential().Password);
        Assert.Equal("OPS_PW", asked[0].Name);
        Assert.Equal(["psremote:wsman:ops@srv01:5985", "psremote:srv01"], asked[0].Keys);

        var missing = Assert.Throws<PsRemoteException>(() => handler.ResolveCredential(Wsman("&credential=secret:OTHER"), null));
        Assert.Contains("OTHER", missing.Message);
        Assert.Contains("host:psremote:srv01", missing.Message);
    }

    // ---- Remote completions arrive deserialized ------------------------------------------------

    [Fact]
    public void Completion_ReadsADeserializedCommandCompletion()
    {
        var match = new PSObject();
        match.Properties.Add(new PSNoteProperty("CompletionText", "Get-Process"));
        match.Properties.Add(new PSNoteProperty("ListItemText", "Get-Process"));
        match.Properties.Add(new PSNoteProperty("ResultType", "Command"));
        match.Properties.Add(new PSNoteProperty("ToolTip", "Get-Process [[-Name] <string[]>]"));
        var bag = new PSObject();
        bag.Properties.Add(new PSNoteProperty("CompletionMatches", new PSObject(new System.Collections.ArrayList { match })));
        bag.Properties.Add(new PSNoteProperty("ReplacementIndex", 0));
        bag.Properties.Add(new PSNoteProperty("ReplacementLength", 8));

        var result = PowerShellCompletionEngine.ReadCompletion(bag);

        Assert.NotNull(result);
        Assert.Equal(8, result.ReplacementLength);
        var item = Assert.Single(result.Completions);
        Assert.Equal("Get-Process", item.CompletionText);
        Assert.Equal("command", item.ResultType);
    }

    // ---- The reattach ledger ------------------------------------------------------------------

    [Fact]
    public void Ledger_RemembersAcrossInstances_AndIsBounded()
    {
        using var temp = TestTempDir.Create("psremote-ledger");
        var dir = temp.File("ledger");
        var id = Guid.NewGuid();
        PsRemoteLedger.In(dir).Record("key-a", id);
        Assert.Equal(id, PsRemoteLedger.In(dir).Lookup("key-a"));

        var ledger = PsRemoteLedger.In(dir);
        for (var i = 0; i < PsRemoteLedger.MaxEntries + 5; i++) ledger.Record($"k{i}", Guid.NewGuid());
        var reread = PsRemoteLedger.In(dir);
        Assert.Null(reread.Lookup("key-a"));
        Assert.NotNull(reread.Lookup($"k{PsRemoteLedger.MaxEntries + 4}"));

        reread.Forget($"k{PsRemoteLedger.MaxEntries + 4}");
        Assert.Null(PsRemoteLedger.In(dir).Lookup($"k{PsRemoteLedger.MaxEntries + 4}"));
        // Instance ids only: nothing in the file that could be a secret or a host's internals.
        Assert.DoesNotContain("password", File.ReadAllText(Path.Combine(dir, "psremote-sessions.json")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ledger_AnUnreadableFile_IsEmpty_NotFatal()
    {
        using var temp = TestTempDir.Create("psremote-ledger");
        var dir = temp.Path;
        File.WriteAllText(Path.Combine(dir, "psremote-sessions.json"), "{ not json");
        Assert.Null(PsRemoteLedger.In(dir).Lookup("x"));
    }

    private static SecureString Secure(string value)
    {
        var s = new SecureString();
        foreach (var c in value) s.AppendChar(c);
        return s;
    }

    [Fact]
    public void DeserializedProcess_FromARemoteRunspace_RendersAsTheProcessTable()
    {
        var o = new PSObject();
        o.TypeNames.Clear();
        o.TypeNames.Add("Deserialized.System.Diagnostics.Process");
        o.Properties.Add(new PSNoteProperty("Id", 42));
        o.Properties.Add(new PSNoteProperty("ProcessName", "pwsh"));
        o.Properties.Add(new PSNoteProperty("CPU", 1.5d));

        var data = PowerShellExecutionEngine.ConvertToObjectData(o, [])!;

        Assert.Equal(BeagleTerm.PowerShell.Types.ObjectKind.Process, data.Kind);
        Assert.Equal("pwsh (42)", data.DisplayName);
        Assert.Equal(["Id", "CPU", "ProcessName"], data.Columns!.Select(c => c.Name));
        Assert.Equal(["42", "1.50", "pwsh"], data.ColumnValues);
        Assert.Contains(data.Actions!, a => a.Value == "Stop-Process -Id");
    }

    [Fact]
    public void DeserializedFile_HasTheFileColumns_ButNoLocalFileActions()
    {
        var o = new PSObject();
        o.TypeNames.Clear();
        o.TypeNames.Add("Deserialized.System.IO.FileInfo");
        o.Properties.Add(new PSNoteProperty("Name", "a.txt"));
        o.Properties.Add(new PSNoteProperty("Mode", "-a---"));
        o.Properties.Add(new PSNoteProperty("Length", 1234L));
        o.Properties.Add(new PSNoteProperty("LastWriteTime", new DateTime(2026, 1, 2, 15, 4, 0)));

        var data = PowerShellExecutionEngine.ConvertToObjectData(o, [])!;

        Assert.Equal(BeagleTerm.PowerShell.Types.ObjectKind.FileInfo, data.Kind);
        Assert.Equal("a.txt", data.DisplayName);
        Assert.Equal(["-a---", "1/2/2026 3:04 PM", "1,234", "a.txt"], data.ColumnValues);
        Assert.Empty(data.Actions!);
    }
}
