using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Reflection;
using BeagleTerm.App;
using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Two sessions built at the same time as the first of their process. The SDK keeps what it finds in its own
/// assemblies in two static caches, cmdlets first and providers after; a build that comes between the two finds
/// the first, takes the assembly for done and gets no provider: a session with no FileSystem (PowerShell #28533).
/// <see cref="DefaultSessionState"/> keeps everybody out until both are written.
/// </summary>
[Collection("TimingSensitive")]
public sealed class PowerShellFirstBuildTests(ITestOutputHelper output)
{
    [Fact]
    public void AHostBuiltWhileTheFirstIsStillLoading_HasTheFileSystem() => SecondOfTwo(() =>
    {
        using var host = new PowerShellHost("a-host");
        return host.GetCurrentDirectory();
    });

    /// <summary>
    /// The daemon's: sm.connect builds one of these. PowerShellWarmup's gate keeps two apart until its wait runs out; the
    /// first here is a build outside the gate, which is what the second meets after that.
    /// </summary>
    [Fact]
    public void ADaemonSession_HasTheFileSystem() => SecondOfTwo(() =>
    {
        using var session = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client");
        return session.Cwd;
    }, firstBuild: () => new PowerShellHost("outside-the-gate").Dispose());

    /// <summary>The window's own: the plugin session.</summary>
    [Fact]
    public void AWindowSession_HasTheFileSystem() => SecondOfTwo(() =>
    {
        using var sessions = new SessionManager();
        return sessions.GetOrCreateDefaultSession().GetCurrentDirectory();
    });

    [Fact]
    public void AJob_HasTheFileSystem() => SecondOfTwo(() =>
    {
        using var job = new BeagleJob(1, "a-job", "(Get-Item -LiteralPath $HOME -ErrorAction Stop).PSProvider.Name", null);
        job.Start();
        Assert.True(job.Finished.Wait(TestTimeouts.Hang), "the job never ended");
        var said = job.Receive();
        Assert.Empty(said.Errors);
        return string.Join("", said.Output);
    });

    /// <summary>
    /// Holds the SDK's first load between its two writes, builds <paramref name="build"/> a second time meanwhile, and
    /// expects both to come up and the second to know its folder.
    /// </summary>
    private static void SecondOfTwo(Func<string?> build, Action? firstBuild = null)
    {
        using var sdk = new SdkCaches();
        Exception? firstFailed = null, secondFailed = null;
        string? where = null;
        var first = Build(firstBuild ?? (() => build()), e => firstFailed = e);
        var second = Build(() => where = build(), e => secondFailed = e);

        using (sdk.StopBetweenTheTwoWrites())
        {
            first.Start();
            Assert.True(SpinWait.SpinUntil(() => sdk.CmdletsAreIn, TestTimeouts.Hang), "the first build never came to the caches");
            second.Start();
            // It stands at the guard behind the first, or nothing held it and it went through the gap.
            Assert.True(SpinWait.SpinUntil(() => DefaultSessionState.WaitingForLoadForTests >= 2 || !second.IsAlive, TestTimeouts.Hang),
                "the second build neither came to the guard nor ended");
        }

        Assert.True(first.Join(TestTimeouts.Hang) && second.Join(TestTimeouts.Hang));
        Assert.Null(firstFailed);
        Assert.Null(secondFailed);
        Assert.False(string.IsNullOrEmpty(where));
    }

    /// <summary>
    /// The SDK's own race, without our guard: still there, gone (then the guard can go), or this test could not tell.
    /// Only a second build that came back out of the gap WITH its FileSystem says it is gone.
    /// </summary>
    /// <remarks>
    /// Both builds load the core assembly alone (CreateDefault2). A full default state also reads the providers of other
    /// assemblies, which Windows has (Certificate, WSMan) and Linux has not, and for each of them the SDK asks its provider
    /// cache for its Count: that takes every lock held here, so on Windows the second build waited for this test.
    /// </remarks>
    [Fact]
    public void TheSdkStillNeedsThis()
    {
        using var sdk = new SdkCaches();
        InitialSessionState? second = null;
        Exception? firstFailed = null, secondFailed = null;
        var first = Build(() => InitialSessionState.CreateDefault2(), e => firstFailed = e);
        var meanwhile = Build(() => second = InitialSessionState.CreateDefault2(), e => secondFailed = e);
        bool inTheGap, cameBack = false;
        using (sdk.StopBetweenTheTwoWrites())
        {
            first.Start();
            SpinWait.SpinUntil(() => sdk.CmdletsAreIn || !first.IsAlive, TestTimeouts.Hang);
            inTheGap = sdk.CmdletsAreIn && !sdk.ProvidersAreIn && first.IsAlive;
            if (inTheGap)
            {
                meanwhile.Start();
                cameBack = meanwhile.Join(TestTimeouts.Hang);
            }
        }
        Assert.True(first.Join(TestTimeouts.Hang), CouldNotTell + "the first build never ended.");
        Assert.True(firstFailed is null, CouldNotTell + $"the first build failed: {firstFailed}");
        Assert.True(inTheGap, CouldNotTell + "the first build never stood between its two writes.");
        Assert.True(cameBack, CouldNotTell + "the second build did not come back while the first stood between its two writes. Either it " +
            "needs something this test holds, or the SDK now makes it wait for the first. A stack of its thread says which.");
        Assert.True(secondFailed is null, CouldNotTell + $"the second build failed: {secondFailed}");
        Assert.True(second!.Commands["Get-Command"].Count > 0, CouldNotTell + "the second build has no cmdlets either.");
        Assert.True(second.Providers["FileSystem"].Count == 0,
            "PowerShell #28533 is fixed in this SDK: a second build had its FileSystem while the first load was still running. " +
            "Remove LoadOnce, DefaultSessionState's load, this class and the statewalk model powershell-load-race.");
    }

    private const string CouldNotTell =
        "Could not tell whether this SDK still has PowerShell #28533. This does NOT say it is fixed: keep LoadOnce, and repair this test. ";

    /// <summary>What src builds without the guard (an empty state, a remote runspace's types) must not start the load either.</summary>
    [Fact]
    public void AnEmptyState_AndARemoteRunspacesTypes_LeaveTheCachesAlone()
    {
        using var sdk = new SdkCaches();
        using (var empty = RunspaceFactory.CreateRunspace(InitialSessionState.Create()))
        {
            empty.Open();
        }
        _ = TypeTable.LoadDefaultTypeFiles();
        Assert.False(sdk.CmdletsAreIn);
        Assert.False(sdk.ProvidersAreIn);
    }

    [Fact]
    public void AStateWithoutAFileSystem_IsRefused_InAFixedSentence()
    {
        var refused = Assert.Throws<BuiltInProvidersMissingException>(() => DefaultSessionState.RequireFileSystem(InitialSessionState.Create()));
        Assert.Equal(refused.Message, RpcErrorScrub.PublicMessage(refused));
        Assert.Equal(refused.Message, ErrorSanitizer.ForClient(refused));
        Assert.Equal(RpcErrorScrub.PublicInternalError, RpcErrorScrub.PublicMessage(new InvalidOperationException("/some/path")));
        // Its text says nothing of what went wrong inside: that is only logged.
        var unsure = new BeagleTerm.SessionServer.PtyHost.PtyHostSpawnUnsureException(new IOException("/some/path"));
        Assert.Equal(("start-unsure", unsure.Message), (RpcErrorScrub.PublicReason(unsure), RpcErrorScrub.PublicMessage(unsure)));
        Assert.DoesNotContain("/some/path", unsure.Message);
    }

    /// <summary>What the load costs a process, for the record: prints, asserts nothing about time.</summary>
    [Fact]
    public void WhatTheLoadCosts()
    {
        using var sdk = new SdkCaches();
        var cold = System.Diagnostics.Stopwatch.StartNew();
        DefaultSessionState.Create();
        var first = cold.Elapsed;
        cold.Restart();
        DefaultSessionState.Create();
        output.WriteLine($"first {first.TotalMilliseconds:0}ms (load included), next {cold.Elapsed.TotalMilliseconds:0}ms");
    }

    private static Thread Build(Action build, Action<Exception> failed) => new(() =>
    {
        try { build(); }
        catch (Exception ex) { failed(ex); }
    }) { IsBackground = true };

    /// <summary>The SDK's two caches as they are in a new process, and the point between their writes.</summary>
    private sealed class SdkCaches : IDisposable
    {
        private static readonly Assembly Core = typeof(PSObject).Assembly;
        private readonly IDictionary _cmdlets = Cache("s_cmdletCache"), _providers = Cache("s_providerCache");

        public SdkCaches() => Empty();

        public bool ProvidersAreIn => _providers.Contains(Core);

        public bool CmdletsAreIn => _cmdlets.Contains(Core);

        /// <summary>
        /// The second write waits for the dictionary's own locks, held here; reading it needs none.
        /// </summary>
        public IDisposable StopBetweenTheTwoWrites()
        {
            var tables = Field(_providers.GetType(), "_tables").GetValue(_providers)!;
            var locks = (object[])Field(tables.GetType(), "_locks").GetValue(tables)!;
            foreach (var one in locks) Monitor.Enter(one);
            return new Release(locks);
        }

        /// <summary>Leaves them whole for the tests after this one, whatever this one left.</summary>
        public void Dispose()
        {
            Empty();
            DefaultSessionState.Create();
        }

        private void Empty()
        {
            _cmdlets.Remove(Core);
            _providers.Remove(Core);
            DefaultSessionState.ForgetLoadForTests();
        }

        private static IDictionary Cache(string name)
        {
            var lazy = Field(Core.GetType("System.Management.Automation.Runspaces.PSSnapInHelpers", throwOnError: true)!, name).GetValue(null)!;
            return (IDictionary)lazy.GetType().GetProperty("Value")!.GetValue(lazy)!;
        }

        private static FieldInfo Field(Type type, string name) =>
            type.GetField(name, BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{type} has no {name}: the SDK or runtime changed, and this test with it");

        private sealed class Release(object[] locks) : IDisposable
        {
            public void Dispose() { foreach (var one in locks) Monitor.Exit(one); }
        }
    }
}
