using System.Collections;
using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The environment a NEW terminal gets on a long-lived Windows daemon (<see cref="IEnvironmentRefresh"/>):
/// the registry's Machine and User <c>Environment</c> values as Explorer builds them, laid over the
/// daemon's own environment and under everything set on purpose. Pure: a fake registry and a fake
/// process environment, so nothing here reads or writes either for real.
/// </summary>
public sealed class EnvironmentRefreshTests
{
    private const string WindowsDir = @"C:\Windows";
    private const string Profile = @"C:\Users\u";

    private sealed class FakeRegistry : IRegistryEnvironmentSource
    {
        public Dictionary<string, RegistryEnvironmentValue> Machine { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, RegistryEnvironmentValue> User { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Unreadable { get; set; }
        public RegistryEnvironmentSnapshot? Read() => Unreadable ? null : new RegistryEnvironmentSnapshot(Machine, User);
    }

    private static RegistryEnvironmentValue Sz(string value) => new(value, Expand: false);
    private static RegistryEnvironmentValue ExpandSz(string value) => new(value, Expand: true);

    /// <summary>A logon as Explorer makes one: session variables, then the registry's, then Path = Machine;User.</summary>
    private static (FakeRegistry Registry, Dictionary<string, string> Process) Logon()
    {
        var registry = new FakeRegistry();
        registry.Machine["Path"] = ExpandSz(@"%SystemRoot%\system32;%SystemRoot%");
        registry.Machine["PATHEXT"] = Sz(".COM;.EXE;.BAT;.CMD");
        registry.User["Path"] = ExpandSz(@"%USERPROFILE%\AppData\Local\Microsoft\WindowsApps");
        registry.User["TEMP"] = ExpandSz(@"%USERPROFILE%\AppData\Local\Temp");

        var process = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Session-scoped: in neither key.
            ["SystemRoot"] = WindowsDir,
            ["USERPROFILE"] = Profile,
            ["APPDATA"] = Profile + @"\AppData\Roaming",
            ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
            ["TEMP"] = Profile + @"\AppData\Local\Temp",
            // The daemon's own tool directory, appended after the logon PATH.
            ["Path"] = @"C:\Windows\system32;C:\Windows;C:\Users\u\AppData\Local\Microsoft\WindowsApps;C:\Program Files\BeagleTerm",
        };
        return (registry, process);
    }

    private static RegistryEnvironmentRefresh Refresh(FakeRegistry registry, Dictionary<string, string> process) =>
        new(registry, name => process.TryGetValue(name, out var v) ? v : null);

    [Fact]
    public void NothingChanged_NewTerminalsSimplyInherit()
    {
        var (registry, process) = Logon();
        var refresh = Refresh(registry, process);

        Assert.Empty(refresh.Changes());
        Assert.False(refresh.Refresh());
        Assert.Empty(refresh.Changes());
    }

    [Fact]
    public void AToolInstalledAfterTheDaemonStarted_IsOnTheNewPath_MachineEntriesBeforeUserEntries()
    {
        var (registry, process) = Logon();
        var refresh = Refresh(registry, process);

        registry.Machine["Path"] = ExpandSz(@"%SystemRoot%\system32;%SystemRoot%;C:\Program Files\nodejs\");
        registry.User["Path"] = ExpandSz(@"%USERPROFILE%\AppData\Local\Microsoft\WindowsApps;%USERPROFILE%\.local\bin");
        Assert.True(refresh.Refresh());

        Assert.Equal(
            @"C:\Windows\system32;C:\Windows;C:\Program Files\nodejs\;C:\Users\u\AppData\Local\Microsoft\WindowsApps;"
            + @"C:\Users\u\.local\bin;C:\Program Files\BeagleTerm",
            refresh.Changes()["Path"]);
    }

    [Fact]
    public void ADaemonThatStartedWithAStalePath_StillGetsTheRegistryEntriesItLacks()
    {
        // The GUI was started before the install and the daemon inherited its PATH: the registry
        // already had the entry when the daemon read it, so there is no change to see — only a gap.
        var (registry, process) = Logon();
        registry.User["Path"] = ExpandSz(@"%USERPROFILE%\AppData\Local\Microsoft\WindowsApps;%USERPROFILE%\.local\bin");
        var refresh = Refresh(registry, process);

        Assert.Equal(
            @"C:\Windows\system32;C:\Windows;C:\Users\u\AppData\Local\Microsoft\WindowsApps;C:\Users\u\.local\bin;C:\Program Files\BeagleTerm",
            refresh.Changes()["Path"]);
    }

    [Fact]
    public void WhatTheDaemonPutAheadOfTheRegistryEntries_KeepsItsPlace()
    {
        var (registry, process) = Logon();
        process["Path"] = @"C:\mine\bin;" + process["Path"];
        var refresh = Refresh(registry, process);

        registry.Machine["Path"] = ExpandSz(@"%SystemRoot%\system32;%SystemRoot%;C:\Tools");
        refresh.Refresh();

        Assert.StartsWith(@"C:\mine\bin;C:\Windows\system32;C:\Windows;C:\Tools;", refresh.Changes()["Path"]);
    }

    [Fact]
    public void AnEntryRemovedFromTheRegistry_IsDropped_AndOneTheDaemonAddedIsNot()
    {
        var (registry, process) = Logon();
        registry.User["Path"] = ExpandSz(@"%USERPROFILE%\AppData\Local\Microsoft\WindowsApps;C:\Old");
        process["Path"] = @"C:\Windows\system32;C:\Windows;C:\Users\u\AppData\Local\Microsoft\WindowsApps;C:\Old;C:\Program Files\BeagleTerm";
        var refresh = Refresh(registry, process);

        registry.User["Path"] = ExpandSz(@"%USERPROFILE%\AppData\Local\Microsoft\WindowsApps");
        refresh.Refresh();

        Assert.Equal(@"C:\Windows\system32;C:\Windows;C:\Users\u\AppData\Local\Microsoft\WindowsApps;C:\Program Files\BeagleTerm",
            refresh.Changes()["Path"]);
    }

    [Fact]
    public void EntriesDifferingInCaseOrATrailingSeparator_AreTheSameEntry()
    {
        var (registry, process) = Logon();
        registry.User["Path"] = ExpandSz(@"%USERPROFILE%\APPDATA\local\Microsoft\WindowsApps\;c:\windows\");
        var refresh = Refresh(registry, process);

        Assert.Empty(refresh.Changes());
    }

    [Fact]
    public void ExpandSz_IsExpandedAgainstTheRegistryAndTheSession_AndAPlainStringIsNot()
    {
        var (registry, process) = Logon();
        var refresh = Refresh(registry, process);

        registry.User["GOPATH"] = ExpandSz(@"%USERPROFILE%\go");
        registry.User["GOBIN"] = ExpandSz(@"%GOPATH%\bin");
        registry.User["LITERAL"] = Sz(@"%USERPROFILE%\as-written");
        registry.User["Path"] = ExpandSz(@"%USERPROFILE%\AppData\Local\Microsoft\WindowsApps;%GOBIN%;%NOT_A_VAR%\x");
        refresh.Refresh();
        var changes = refresh.Changes();

        Assert.Equal(@"C:\Users\u\go", changes["GOPATH"]);
        Assert.Equal(@"C:\Users\u\go\bin", changes["GOBIN"]);
        Assert.Equal(@"%USERPROFILE%\as-written", changes["LITERAL"]);
        Assert.EndsWith(@";C:\Users\u\go\bin;%NOT_A_VAR%\x;C:\Program Files\BeagleTerm", changes["Path"]);
    }

    [Fact]
    public void AUserValueOverridesTheMachineValue_ExceptPathWhichIsBoth()
    {
        var (registry, process) = Logon();
        var refresh = Refresh(registry, process);

        registry.Machine["JAVA_HOME"] = Sz(@"C:\jdk-machine");
        registry.User["JAVA_HOME"] = Sz(@"C:\jdk-user");
        refresh.Refresh();

        Assert.Equal(@"C:\jdk-user", refresh.Changes()["JAVA_HOME"]);
    }

    [Fact]
    public void AChangedValue_IsRefreshedOnlyWhereTheDaemonStillHasTheRegistrysOldValue()
    {
        var (registry, process) = Logon();
        registry.User["FROM_REGISTRY"] = Sz("old");
        registry.User["SET_BY_DAEMON"] = Sz("old");
        process["FROM_REGISTRY"] = "old";
        process["SET_BY_DAEMON"] = "deliberate";
        process["ALREADY_SET"] = "deliberate";
        var refresh = Refresh(registry, process);

        registry.User["FROM_REGISTRY"] = Sz("new");
        registry.User["SET_BY_DAEMON"] = Sz("new");
        registry.User["ALREADY_SET"] = Sz("new");
        refresh.Refresh();
        var changes = refresh.Changes();

        Assert.Equal("new", changes["FROM_REGISTRY"]);
        Assert.False(changes.ContainsKey("SET_BY_DAEMON"));
        Assert.False(changes.ContainsKey("ALREADY_SET"));
    }

    [Fact]
    public void AVariableDeletedFromTheRegistry_IsRemoved_SessionVariablesNeverAre()
    {
        var (registry, process) = Logon();
        registry.User["GONE"] = Sz("x");
        process["GONE"] = "x";
        var refresh = Refresh(registry, process);

        registry.User.Remove("GONE");
        registry.User.Remove("TEMP");
        process["TEMP"] = @"C:\elsewhere"; // the daemon's own TEMP is not the registry's: kept
        refresh.Refresh();
        var changes = refresh.Changes();

        Assert.True(changes.ContainsKey("GONE"));
        Assert.Null(changes["GONE"]);
        Assert.False(changes.ContainsKey("TEMP"));
        foreach (var session in new[] { "SystemRoot", "USERPROFILE", "APPDATA" })
            Assert.False(changes.ContainsKey(session));
    }

    [Fact]
    public void AnUnreadableRegistry_KeepsTheLastRead()
    {
        var (registry, process) = Logon();
        var refresh = Refresh(registry, process);
        registry.User["NEW"] = Sz("1");
        refresh.Refresh();

        registry.Unreadable = true;
        Assert.False(refresh.Refresh());
        Assert.Equal("1", refresh.Changes()["NEW"]);
    }

    [Theory]
    [InlineData(@"%A%\x", @"1\x")]
    [InlineData(@"%a%%B%", "12")]
    [InlineData(@"%NOPE%\%A%", @"%NOPE%\1")]
    [InlineData("50%", "50%")]
    [InlineData("%%", "%%")]
    [InlineData("plain", "plain")]
    public void Expand_ReplacesKnownNames_AndLeavesTheRestAsWritten(string value, string expected)
    {
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["A"] = "1", ["B"] = "2" };
        Assert.Equal(expected, RegistryEnvironmentMerge.Expand(value, n => vars.TryGetValue(n, out var v) ? v : null));
    }

    private sealed class FixedRefresh(Dictionary<string, string?> changes) : IEnvironmentRefresh
    {
        public IReadOnlyDictionary<string, string?> Changes() => changes;
    }

    [Fact]
    public void ANewTerminal_GetsTheRefresh_UnderTheSessionsOwnValues()
    {
        var parent = new Hashtable { ["USERPROFILE"] = Profile, ["EDITOR"] = "notepad", ["GONE"] = "x" };
        var refresh = new FixedRefresh(new()
        {
            ["NEWTOOL_HOME"] = @"C:\newtool",
            ["EDITOR"] = "code",
            ["MINE"] = "registry",
            ["GONE"] = null,
            ["TERM"] = "registry",
        });
        var overlay = new Dictionary<string, string?> { ["MINE"] = "session" };

        var env = PtyEnvironment.Build(80, 24, overlay, parent, refresh: refresh);

        Assert.Equal(@"C:\newtool", env["NEWTOOL_HOME"]);
        Assert.Equal("code", env["EDITOR"]);
        Assert.Equal("session", env["MINE"]);
        Assert.False(env.ContainsKey("GONE"));
        Assert.Equal(Profile, env["USERPROFILE"]);
        // The daemon's per-terminal variables are set after it, so it cannot displace them.
        Assert.Equal("xterm-256color", env["TERM"]);
    }

    [Fact]
    public void ARunspace_SeesTheRefresh_UnderItsOwnValues_AndHandsItToNativeCommands()
    {
        // Names the test process does not have, so "differs from the process" is the refresh's doing.
        var refresh = new FixedRefresh(new()
        {
            ["BEAGLE_REFRESH_UNIT_NEW"] = "registry",
            ["BEAGLE_REFRESH_UNIT_MINE"] = "registry",
        });
        var env = new SessionEnvironment(refresh: refresh);
        Assert.True(env.DiffersFromProcess);

        env.Set("BEAGLE_REFRESH_UNIT_MINE", "session");

        Assert.Equal("registry", env.Get("BEAGLE_REFRESH_UNIT_NEW"));
        Assert.Equal("session", env.Get("BEAGLE_REFRESH_UNIT_MINE"));
        Assert.Equal("registry", env.Snapshot()["BEAGLE_REFRESH_UNIT_NEW"]);
        var launch = env.SnapshotLaunchChanges();
        Assert.Equal("registry", launch["BEAGLE_REFRESH_UNIT_NEW"]);
        Assert.Equal("session", launch["BEAGLE_REFRESH_UNIT_MINE"]);
        // The PTY overlay stays the session's own: PtyEnvironment lays the refresh itself.
        Assert.False(env.SnapshotOverlay().ContainsKey("BEAGLE_REFRESH_UNIT_NEW"));
        Assert.Null(Environment.GetEnvironmentVariable("BEAGLE_REFRESH_UNIT_NEW"));
        Assert.Equal("registry", env.Fork().Get("BEAGLE_REFRESH_UNIT_NEW"));
    }

    [Fact]
    public void WithNoRefresh_ARunspaceIsExactlyTheProcess()
    {
        var env = new SessionEnvironment(refresh: EnvironmentRefresh.None);
        Assert.False(env.DiffersFromProcess);
        Assert.False(env.OverridesSearchPath);
        Assert.Empty(env.SnapshotLaunchChanges());
    }
}
