using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PsRemote;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// <c>psremote://localhost?transport=wsman</c> against WinRM on the machine running the tests.
///
/// <para>
/// Needs a THROWAWAY Windows machine with remoting turned on, which is what the
/// <c>wsman-remoting</c> job of <c>.github/workflows/dotnet-tests.yml</c> makes of a hosted
/// <c>windows-latest</c> runner (<c>scripts/ci/setup-wsman-loopback.ps1</c>: Enable-PSRemoting, a
/// JEA-style restricted endpoint, an HTTPS listener with a self-signed certificate). Opt-in with
/// <c>BEAGLE_WSMAN_TESTS=1</c>; never on a developer's machine or a shared box, whose WinRM
/// configuration is theirs.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "WSMan")]
public sealed class PsRemoteWsmanIntegrationTests
{
    /// <summary>The restricted endpoint the CI setup registers: only Get-Date and Get-Command are visible.</summary>
    internal const string JeaEndpoint = "BeagleTerm.Jea";

    private readonly ITestOutputHelper _output;

    public PsRemoteWsmanIntegrationTests(ITestOutputHelper output) => _output = output;

    private static void RequireWsman()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "WinRM (WSMan) remoting is a Windows client");
        Skip.IfNot(Environment.GetEnvironmentVariable("BEAGLE_WSMAN_TESTS") == "1",
            "set BEAGLE_WSMAN_TESTS=1 on a throwaway machine with remoting enabled (the CI wsman-remoting job)");
    }

    private static PsRemoteTransportConfig Config(string options = "") =>
        (PsRemoteTransportConfig)TransportConfig.Parse("psremote://localhost?transport=wsman" + options)!;

    [SkippableFact]
    public async Task Open_GetProcess_ArrivesAsObjects()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var channel = await PsRemoteChannel.OpenAsync(Config(), null, "wsman-objects", null, cts.Token);
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, Config().Uri!);

        Assert.True(channel.CanReattach);
        var objects = new List<ObjectData>();
        var errors = new List<string>();
        await sm.ExecuteAsync("Get-Process | Select-Object -First 3", _ => { }, objects.Add, errors.Add, cts.Token);

        Assert.Empty(errors);
        Assert.Equal(3, objects.Count);
        Assert.All(objects, o => Assert.NotEmpty(o.Properties));
        _output.WriteLine(string.Join(", ", objects.Select(o => o.DisplayName)));
    }

    [SkippableFact]
    public async Task JeaEndpoint_RefusesWhatItDoesNotExpose_Cleanly()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var config = Config($"&configuration={JeaEndpoint}");
        var channel = await PsRemoteChannel.OpenAsync(config, null, "wsman-jea", null, cts.Token);
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, config.Uri!);

        Assert.True(channel.Endpoint.IsRestricted, $"language mode {channel.Endpoint.LanguageMode}");

        // What the endpoint exposes runs (no exit-capture script is sent to a NoLanguage endpoint).
        var allowed = new List<ObjectData>();
        var allowedText = new List<OutputBlock>();
        await sm.ExecuteAsync("Get-Date", allowedText.Add, allowed.Add, _ => { }, cts.Token);
        Assert.True(allowed.Count + allowedText.Count > 0);

        // What it does not is refused, with the endpoint's own words, as a command error — the
        // session stays usable.
        // A remote endpoint reports it on the error stream, or as a terminating error: either way
        // the user reads the endpoint's own refusal, never the opaque internal error.
        var errors = new List<string>();
        string shown;
        try
        {
            await sm.ExecuteAsync("Get-Process", _ => { }, _ => { }, errors.Add, cts.Token);
            shown = string.Join("\n", errors);
        }
        catch (Exception ex)
        {
            shown = PsRpcHandler.DescribeExecFault("sm.exec", ex);
        }
        _output.WriteLine(shown);
        Assert.Contains("Get-Process", shown);
        Assert.NotEqual(RpcErrorScrub.PublicInternalError, shown);

        await sm.ExecuteAsync("Get-Date", _ => { }, _ => { }, _ => { }, cts.Token);
    }

    [SkippableFact]
    public async Task MissingEndpoint_IsReportedByName()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ex = await Assert.ThrowsAsync<PsRemoteException>(() =>
            PsRemoteChannel.OpenAsync(Config("&configuration=No.Such.Endpoint"), null, "wsman-missing", null, cts.Token));
        _output.WriteLine($"{ex.Reason}: {ex.Message} | {ex.Detail}");
        Assert.Equal(PsRemoteFailure.EndpointUnavailable, ex.Reason);
        Assert.Contains("No.Such.Endpoint", ex.Message);
    }

    [SkippableFact]
    public async Task Disconnect_ThenReconnect_ResumesARunningCommandsOutput()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var runspace = await PsRemoteConnector.OpenAsync(Config(), null, cts.Token);
        using var host = PowerShellHost.ForRemoteRunspace(runspace, BeagleServices.Converters, "wsman-resume");

        var lines = new List<string>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLine(string s) { lock (lines) lines.Add(s); first.TrySetResult(); }
        var run = host.ExecuteAsync("1..6 | ForEach-Object { \"tick $_\"; Start-Sleep -Milliseconds 700 }",
            o => OnLine(o.Content), o => OnLine(o.DisplayName), _ => { }, cts.Token);

        await first.Task.WaitAsync(cts.Token);
        // The network goes away: the session, and the command in it, stay on the server.
        runspace.Disconnect();
        Assert.False(run.IsCompleted, "a disconnected command must not be reported finished");
        await Task.Delay(1500, cts.Token);

        runspace.Connect();
        Assert.True(host.ResumeDisconnected());
        await run.WaitAsync(cts.Token);

        lock (lines)
        {
            _output.WriteLine(string.Join(" | ", lines));
            for (var i = 1; i <= 6; i++) Assert.Contains($"tick {i}", lines);
        }
    }

    [SkippableFact]
    public async Task DaemonRestart_ReattachesTheSameSession_ByInstanceId()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var config = Config();

        // The daemon that started it lets go at exit (ReleaseForReattach), leaving it disconnected.
        var channel = await PsRemoteChannel.OpenAsync(config, null, "wsman-restart-a", null, cts.Token);
        var id = channel.InstanceId;
        using (var before = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, config.Uri!))
        {
            await before.ExecuteAsync("$global:kept = 'still here'", _ => { }, _ => { }, _ => { }, cts.Token);
            Assert.True(channel.ReleaseForReattach());
        }

        // It is listed among the user's sessions on the host...
        var listed = await PsRemoteConnector.ListDisconnectedAsync(config, null, cts.Token);
        Assert.Contains(listed, s => s.InstanceId == id);

        // ...and the next daemon picks the SAME session up, state intact.
        var again = await PsRemoteChannel.OpenAsync(config, null, "wsman-restart-b", id, cts.Token);
        using var after = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-2", again, config.Uri!);
        Assert.True(again.Reattached);
        Assert.Equal(id, again.InstanceId);
        var said = new List<string>();
        await after.ExecuteAsync("$global:kept", o => said.Add(o.Content), o => said.Add(o.DisplayName), _ => { }, cts.Token);
        Assert.Contains("still here", string.Join("\n", said));
    }

    [SkippableFact]
    public async Task Https_SelfSignedCertificate_IsRefusedByDefault_AndAcceptedOnlyWithTheOptIn()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        var refused = await Assert.ThrowsAsync<PsRemoteException>(() =>
            PsRemoteChannel.OpenAsync(Config("&ssl=1"), null, "wsman-https-default", null, cts.Token));
        _output.WriteLine($"{refused.Reason}: {refused.Message} | {refused.Detail}");
        Assert.Equal(PsRemoteFailure.CertificateRejected, refused.Reason);

        var insecure = Config("&ssl=1&skipca=1&skiprevocation=1");
        Assert.True(insecure.SkipsCertificateChecks);
        var channel = await PsRemoteChannel.OpenAsync(insecure, null, "wsman-https-optin", null, cts.Token);
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, insecure.Uri!);
        var objects = new List<ObjectData>();
        await sm.ExecuteAsync("Get-Process | Select-Object -First 1", _ => { }, objects.Add, _ => { }, cts.Token);
        Assert.Single(objects);
    }
}
