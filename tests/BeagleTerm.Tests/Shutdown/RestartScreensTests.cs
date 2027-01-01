using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// <see cref="RestartScreens"/> with the record that leads to its files: the two halves of
/// <c>tests/Statewalk/models/checked/restart-screen.kdl</c>. The key's protection is a stand-in; Windows' own is not used here.
/// </summary>
public sealed class RestartScreensTests : IDisposable
{
    private const string Marker = "a line that was on the screen";
    private readonly TestTempDir _temp = TestTempDir.Create("restart-screens");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly UnprotectedTestKey _key = new();
    private PolicyAnswer _policy = PolicyAnswer.None;
    private string Dir => Path.Combine(_temp.Path, "screens");
    private string[] Files => Directory.Exists(Dir) ? Directory.GetFiles(Dir, "*" + RestartScreens.Extension + "*") : [];

    public void Dispose() => _temp.Dispose();

    private RestartScreens Server() => new(Dir, _temp.File(RestartScreens.SettingsFileName), _key, () => _policy, _time);
    private RestartRecord Record(string instance, string boot) => new(_temp.File(RestartRecord.FileName), _ => false, _ => false, instanceId: instance,
        boot: new BootIdentity(boot, null, DateTimeOffset.UnixEpoch), time: _time);
    private static Dictionary<string, RestartEntry> Running(params string[] ids) =>
        ids.ToDictionary(id => id, _ => new RestartEntry { Started = RestartCommandLine.Of(["bash"]), Shell = true });

    private RestartScreens Saved(string id = "p-1", string text = Marker)
    {
        var screens = Server();
        Assert.True(screens.Begin());
        screens.Save(id, text, 1);
        return screens;
    }

    [Fact]
    public void WhatWasSaved_IsReadByTheNextServer_AndIsNotReadableOnDisk()
    {
        Saved();
        Assert.Equal(Marker, Server().Load("p-1"));
        var file = Assert.Single(Files);
        Assert.DoesNotContain("p-1", Path.GetFileName(file), StringComparison.Ordinal);
        Assert.DoesNotContain("on the screen", Encoding.Latin1.GetString(File.ReadAllBytes(file)), StringComparison.Ordinal);
    }

    [Fact]
    public void AFileThatWasChanged_OrIsAnotherTerminals_IsNotShown()
    {
        var screens = Saved();
        File.Copy(screens.PathOf("p-1"), screens.PathOf("p-2"));
        Assert.Null(screens.Load("p-2"));
        var bytes = File.ReadAllBytes(screens.PathOf("p-1"));
        bytes[^1] ^= 1;
        File.WriteAllBytes(screens.PathOf("p-1"), bytes);
        Assert.Null(screens.Load("p-1"));
    }

    [Fact]
    public void WithoutTheSystemsProtection_NothingIsSaved()
    {
        var screens = new RestartScreens(Dir, _temp.File("s.json"), new UnprotectedTestKey { IsOsProtected = false }, () => PolicyAnswer.None, _time);
        Assert.False(screens.Begin());
        screens.Save("p-1", Marker, 1);
        Assert.False(screens.State.Supported);
        Assert.Empty(Files);
    }

    [Fact]
    public void AKeyThatCannotBeOpened_SavesNothing()
    {
        _key.Fails = true;
        var screens = Server();
        screens.Begin();
        screens.Save("p-1", Marker, 1);
        Assert.Empty(Files);
        Assert.Equal(new SavedScreensState(true, false, RestartScreens.NoKey), screens.State);
    }

    [Fact]
    public void AScreenIsSavedWhenItChanged_AndNotAllTheTime()
    {
        var screens = Saved();
        _time.Advance(RestartScreens.Interval);
        Assert.False(screens.Wants("p-1", 1));
        Assert.True(screens.Wants("p-1", 2));
        screens.Save("p-1", "more", 2);
        Assert.False(screens.Wants("p-1", 3));
    }

    [Fact]
    public void TurnedOff_EverythingIsGone_AlsoForAnotherServerOnTheSameData_AndStaysOff()
    {
        var other = Server();
        var screens = Saved();
        Assert.True(other.Begin());
        Assert.True(screens.Set(false));
        Assert.Empty(Directory.GetFiles(Dir));
        Assert.False(other.Begin());
        other.Save("p-1", Marker, 2);
        Assert.Empty(Files);
        Assert.Equal(new SavedScreensState(true, false, null), Server().State);
    }

    /// <summary>A window tells this host what the user chose on another computer, and how long ago.</summary>
    [Fact]
    public void OfTwoComputersChoices_TheNewerCounts_InWhateverOrderTheyAreTold_AndWhateverTheirClocksSay()
    {
        var host = Saved();
        Assert.Null(host.Asked.Choice);

        var off = new SavedScreensChoice(false, "slow-clock", 5);
        Assert.True(host.Take(off, 1000));
        Assert.Empty(Directory.GetFiles(Dir));
        Assert.True(host.Take(new(true, "fast-clock", long.MaxValue), 2000));
        Assert.True(host.Take(new(true, "fast-clock", long.MaxValue), 1000));
        Assert.Equal(off, Server().Asked.Choice);
        Assert.False(Server().Begin());

        // One computer's own choices are told apart by its clock, however long the word of them took.
        Assert.True(host.Take(new(true, "slow-clock", 6), 60_000));
        Assert.True(Server().Begin());
        Assert.True(host.Take(off, 0));
        Assert.True(host.Asked.Choice!.On);

        Assert.True(host.Take(new(false, "fast-clock", 1), 500));
        Assert.False(host.Asked.Choice!.On);
        Assert.True(host.Set(true));
        Assert.True(Server().Asked.Choice!.On);
    }

    [Fact]
    public void AChoiceWithoutATime_IsOlderThanAnyOther_AndAnOffIsNotUndoneByAnotherOne()
    {
        File.WriteAllText(_temp.File(RestartScreens.SettingsFileName), """{"On":false}""");
        var screens = Server();
        Assert.False(screens.Asked.Choice!.On);
        Assert.Null(screens.Asked.Age);
        Assert.True(screens.Take(new(true, "other", 0), null));
        Assert.False(Server().Asked.Choice!.On);
        Assert.True(screens.Take(new(true, "other", 7), 5000));
        Assert.True(Server().Asked.Choice!.On);
    }

    /// <summary>The same files, by a clock that was set back an hour.</summary>
    private RestartScreens SetBack() => new(Dir, _temp.File(RestartScreens.SettingsFileName), _key, () => _policy, new FakeTimeProvider(_time.GetUtcNow().AddHours(-1)));

    [Fact]
    public void AfterTheClockWasSetBack_ANewOffIsTaken_AndTheOldOnIsNotToldAsNew()
    {
        Server().Set(true);
        var screens = SetBack();
        Assert.True(screens.Asked.Choice!.On);
        Assert.Null(screens.Asked.Age);
        Assert.True(screens.Take(new(false, "other", 7), 20));
        Assert.False(screens.Asked.Choice!.On);
    }

    [Fact]
    public void AfterTheClockWasSetBack_AnOffStands_AndTheUsersNextChoiceIsTheNewerOne()
    {
        Server().Set(false);
        var off = Server().Asked.Choice!;
        var screens = SetBack();
        Assert.Equal(0, screens.Asked.Age);
        Assert.True(screens.Take(new(true, "other", 7), 0));
        Assert.Equal(off, screens.Asked.Choice);

        // Another computer's choice stands in between, and this one's own time is not forgotten.
        _time.Advance(TimeSpan.FromMinutes(1));
        Server().Take(new(true, "other", 9), 0);
        Assert.Equal("other", SetBack().Asked.Choice!.By);
        Assert.True(SetBack().Set(false));
        var next = SetBack().Asked.Choice!;
        Assert.Equal(off.By, next.By);
        Assert.True(next.At > off.At);
    }

    [Fact]
    public void WhileAnotherServerChangesTheSetting_AToldOnWaits_AndTheUsersOffHolds()
    {
        var screens = new RestartScreens(Dir, _temp.File(RestartScreens.SettingsFileName), _key, () => _policy, _time) { LockWait = TimeSpan.FromMilliseconds(50) };
        using (new FileStream(_temp.File(RestartScreens.SettingsFileName) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(screens.Take(new(true, "other", 7), 0));
            Assert.Null(screens.Asked.Choice);
            Assert.True(screens.Set(false));
        }
        Assert.False(Server().Asked.Choice!.On);
    }

    /// <summary>It may say off: only the user of this computer, or an off, stands in for it.</summary>
    [Fact]
    public void WhileTheSettingCannotBeRead_ToldOnIsRefused_AndToldOffIsTaken()
    {
        Saved();
        File.WriteAllText(_temp.File(RestartScreens.SettingsFileName), "{");
        var screens = Server();
        Assert.True(screens.Asked.Unreadable);
        Assert.False(screens.Take(new(true, "other", 7), 0));
        Assert.Equal("{", File.ReadAllText(_temp.File(RestartScreens.SettingsFileName)));
        Assert.True(screens.Take(new(false, "other", 6), 5000));
        Assert.Empty(Files);
        Assert.False(Server().Asked.Choice!.On);
    }

    [Fact]
    public void TheAdministratorsOff_IsToldAsOneChoice_HoweverOftenItIsAskedFor()
    {
        var screens = Server();
        Assert.True(screens.Set(true));
        _policy = PolicyAnswer.Off;
        var asked = screens.Asked;
        Assert.False(asked.Choice!.On);
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(asked.Choice, screens.Asked.Choice);
        Assert.Equal(60_000, screens.Asked.Age);
        _policy = PolicyAnswer.Unreadable;
        Assert.True(screens.Asked.Unreadable);
        // The user's own off needs no administrator.
        Assert.True(screens.Set(false));
        Assert.False(screens.Asked.Choice!.On);
    }

    /// <summary>What was typed at a prompt that showed it, and whatever else holds a credential, is in no file; the rest is.</summary>
    [Fact]
    public void ALineWithACredential_IsNotSaved_AndNoOlderCommandStandsForIt()
    {
        var screens = Saved(text: "me@box:~$ ls\r\none.txt\r\nPassword: hunter2\r\nme@box:~$ export API_TOKEN=abcdefgh12345\r\nme@box:~$ ");
        var saved = Server().Read("p-1")!;
        Assert.Contains("one.txt", saved.Rows, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", saved.Rows, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdefgh12345", saved.Rows, StringComparison.Ordinal);
        Assert.Null(saved.Command);
        // Too short for a written secret, and still what somebody answered: neither the line nor the command.
        screens.Save("p-1", "me@box:~$ tool 'password: hunter2'\r\nme@box:~$ ", 2);
        Assert.DoesNotContain("hunter2", Server().Read("p-1")!.Rows, StringComparison.Ordinal);
        Assert.Null(Server().Read("p-1")!.Command);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(screens.PathOf("p-1")));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Dir));
        }
    }

    [Theory]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----\r\nb3BlbnNzaC1r\r\nZXktdjEAAAAA\r\n-----END OPENSSH PRIVATE KEY-----\r\n$ ls -l")]
    [InlineData("b3BlbnNzaC1r\r\nZXktdjEAAAAA\r\n-----END OPENSSH PRIVATE KEY-----\r\n$ ls -l")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\r\nb3BlbnNzaC1r\r\nZXktdjEAAAAA\r\n$ ls -l")]
    public void APrintedPrivateKey_IsLeftOut_AlsoWithoutOneOfItsEnds(string rows)
    {
        var kept = SavedLines.WithoutCredentials(rows);
        Assert.DoesNotContain("b3Blbn", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("ZXktdj", kept, StringComparison.Ordinal);
        Assert.EndsWith("$ ls -l", kept, StringComparison.Ordinal);
    }

    [Fact]
    public void TheAdministratorsOff_Wins_AndDeletes()
    {
        var screens = Saved();
        _policy = PolicyAnswer.Off;
        Assert.Null(screens.Load("p-1"));
        Assert.False(screens.Begin());
        Assert.Empty(Files);
        Assert.True(screens.Set(true));
        Assert.Equal(new SavedScreensState(true, false, RestartScreens.ByOrganization), screens.State);
    }

    [Fact]
    public void APolicyThatCannotBeRead_SavesNothing_AndDeletesNothing()
    {
        var screens = Saved();
        _policy = PolicyAnswer.Unreadable;
        Assert.False(screens.Begin());
        screens.Save("p-1", "more", 2);
        Assert.Equal(RestartScreens.PolicyUnreadable, screens.State.Why);
        _policy = PolicyAnswer.None;
        Assert.Equal(Marker, screens.Load("p-1"));
    }

    [Fact]
    public void ASettingThatCannotBeRead_SavesNothing()
    {
        Saved();
        File.WriteAllText(_temp.File(RestartScreens.SettingsFileName), "{");
        var screens = Server();
        Assert.False(screens.Begin());
        Assert.Equal(RestartScreens.SettingUnreadable, screens.State.Why);
        Assert.Single(Files);
    }

    [Fact]
    public void ClosedWhileAPassHasItsScreen_ItIsNotWrittenBack()
    {
        var screens = Saved();
        screens.Delete("p-1");
        screens.Save("p-1", Marker, 2);
        Assert.Empty(Files);
    }

    [Fact]
    public void AClearedScreen_KeepsNoFile()
    {
        var screens = Saved();
        screens.Save("p-1", "", 2);
        Assert.Empty(Files);
    }

    [Fact]
    public void TheNumberOfFiles_IsBounded()
    {
        var screens = Server();
        screens.Begin();
        for (var i = 0; i < RestartScreens.MaxFiles + 3; i++) screens.Save("p-" + i, Marker, 1);
        Assert.Equal(RestartScreens.MaxFiles, Files.Length);
    }

    /// <summary>The model's path: shown, named, saved, dropped, swept. At every step a server that starts now finds the lines.</summary>
    [Fact]
    public void TheOldFile_GoesOnlyAfterTheNewTerminalHasItsOwn_AndARecordOfIt()
    {
        var first = Saved("p-old");
        first.Sweep(Record("one", "boot-1").Write(Running("p-old"), first.Has)!, ["p-old"]);

        var record = Record("two", "boot-2");
        var screens = Server();
        screens.Begin();
        Assert.NotNull(record.Peek("p-old"));
        Assert.Equal(Marker, screens.Load("p-old"));

        record.MoveTo("p-old", "p-new", "p-old");
        Assert.Equal(Marker, Found("p-new"));

        // A pass that could not save the new screen.
        _time.Advance(TimeSpan.FromMinutes(5));
        screens.Sweep(record.Write(Running("p-new"), screens.Has)!, ["p-new"]);
        Assert.Equal(Marker, Found("p-new"));

        screens.Save("p-new", Marker + ", and more", 1);
        Assert.True(File.Exists(screens.PathOf("p-old")));
        screens.Sweep(record.Write(Running("p-new"), screens.Has)!, ["p-new"]);
        Assert.False(File.Exists(screens.PathOf("p-old")));
        Assert.Equal(Marker + ", and more", Found("p-new"));

        string? Found(string id)
        {
            var next = Server();
            var lost = Record("three", "boot-3").Peek(id);
            return lost is null ? null : next.Load(id) ?? (lost.Entry.ScreenOf is { } of ? next.Load(of) : null);
        }
    }

    [Fact]
    public void ClosedBeforeItHasAFileOfItsOwn_TheOldFileIsNamedToBeDeleted()
    {
        Record("one", "boot-1").Write(Running("p-old"));
        var record = Record("two", "boot-2");
        record.MoveTo("p-old", "p-new", "p-old");
        Assert.Equal("p-old", record.Forget("p-new"));
        Assert.Null(Record("three", "boot-3").Peek("p-new"));
    }

    [Fact]
    public void AFileNobodyLeadsTo_IsDeleted_OnceItCannotBeAnotherServersNewOne()
    {
        var screens = Saved();
        screens.Sweep(new HashSet<string>(), []);
        Assert.Single(Files);
        _time.Advance(RestartScreens.Unnamed + TimeSpan.FromMinutes(1));
        screens.Sweep(new HashSet<string>(), []);
        Assert.Empty(Files);
    }

    [Fact]
    public void ALostTerminalTheUserDismisses_TakesTheFileThatStoodForItAlong()
    {
        Record("one", "boot-1").Write(Running("p-old"));
        Record("two", "boot-2").MoveTo("p-old", "p-new", "p-old");
        Assert.Equal(["p-new", "p-old"], Record("three", "boot-3").ForgetLost("p-new").Order());
    }

    [Fact]
    public void DismissedAfterItWasReopened_TheNewTerminalKeepsItsLines()
    {
        Saved("p-old");
        Record("one", "boot-1").Write(Running("p-old"));
        var record = Record("two", "boot-2");
        record.MoveTo("p-old", "p-new", "p-old");

        Assert.Empty(record.ForgetLost("p-old"));

        var lost = Record("three", "boot-3").Peek("p-new");
        Assert.Equal(Marker, Server().Load(lost!.Entry.ScreenOf!));
    }

    [Fact]
    public void FilesThatAreNotOurs_StayInTheFolder()
    {
        var screens = Saved();
        string[] others = ["notes.txt", "a.screen", "vault.key.dpapi", new string('a', 64) + ".screen.bak", new string('g', 64) + ".screen"];
        foreach (var name in others) File.WriteAllText(Path.Combine(Dir, name), "the user's");
        _time.Advance(RestartScreens.Unnamed + TimeSpan.FromMinutes(1));

        screens.Sweep(new HashSet<string>(), []);
        screens.Set(false);

        Assert.Equal(others.Order(), Directory.GetFiles(Dir).Select(f => Path.GetFileName(f)!).Order());
    }

    [Fact]
    public async Task TwoServersThatNeedAKeyAtOnce_UseOne()
    {
        var other = Server();
        Assert.True(other.Begin());
        Task? beside = null;
        var first = new RestartScreens(Dir, _temp.File(RestartScreens.SettingsFileName), new UnprotectedTestKey
        {
            // Between looking for a key and writing one. The other server gets as far as it can.
            BeforeCreating = () =>
            {
                beside = Task.Run(() => other.Save("p-2", Marker, 1));
                Thread.Sleep(300);
            },
        }, () => _policy, _time);
        Assert.True(first.Begin());
        first.Save("p-1", Marker, 1);
        await beside!.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(Marker, Server().Load("p-1"));
        Assert.Equal(Marker, Server().Load("p-2"));
    }

    [Fact]
    public void UnderANewKey_OrWithItsFileGone_AScreenIsSavedAgain()
    {
        var screens = Saved();
        var other = Server();
        other.Set(false);
        other.Set(true);
        other.Begin();
        other.Save("p-2", Marker, 1);

        Assert.True(screens.Begin());
        Assert.False(screens.Has("p-1"));
        screens.Save("p-1", Marker, 1);
        Assert.Equal(Marker, Server().Load("p-1"));

        File.Delete(screens.PathOf("p-1"));
        Assert.True(screens.Begin());
        Assert.True(screens.Wants("p-1", 1));
    }

    [Fact]
    public void ADamagedKey_SavesNothing_AndIsReplacedOnlyByTurningItOffAndOn()
    {
        Directory.CreateDirectory(Dir);
        var key = Path.Combine(Dir, RestartScreens.KeyFileName);
        File.WriteAllBytes(key, [1, 2, 3]);
        var screens = Saved();
        Assert.Empty(Files);
        Assert.Equal(RestartScreens.NoKey, screens.State.Why);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(key));

        screens.Set(false);
        screens.Set(true);
        Assert.True(screens.Begin());
        screens.Save("p-1", Marker, 1);
        Assert.Equal(Marker, Server().Load("p-1"));
    }

    [Fact]
    public void LinesThatStayedTheSame_AreNotWrittenAgain()
    {
        var screens = Saved();
        var bytes = File.ReadAllBytes(screens.PathOf("p-1"));
        _time.Advance(RestartScreens.Interval);
        screens.Save("p-1", Marker, 2);
        // Each write has a nonce of its own.
        Assert.Equal(bytes, File.ReadAllBytes(screens.PathOf("p-1")));
        Assert.False(screens.Wants("p-1", 2));
    }

    [Theory]
    [InlineData("key=lent-value-123 end")]
    [InlineData("key=lent-\u001b[31mvalue\u001b[0m-123 end")]
    [InlineData("key=lent-va\r\nlue-123 end")]
    public void AValueLentToThisServer_IsNotInTheFile(string shown)
    {
        var lent = RedactionSet.From([new SecretLease("API_KEY", [], "lent-value-123", SecretDelivery.Auto, DateTimeOffset.MaxValue)]);
        var screens = new RestartScreens(Dir, _temp.File(RestartScreens.SettingsFileName), _key, () => _policy, _time, secrets: () => lent);
        Assert.True(screens.Begin());
        screens.Save("p-1", shown, 1);

        var kept = Regex.Replace(Server().Load("p-1")!, "\u001b\\[[0-9;]*m|\r\n", "");
        Assert.Equal("key=\u2039secret:API_KEY\u203a end", kept);
    }

    [Theory]
    [InlineData("curl -H key=\u2039secret:API_KEY\u203a host", false)]
    [InlineData("password=\u2039secret:API_KEY\u203a", false)]
    [InlineData("password=\u2039secret:API_KEY\u203a token=another-value-1", true)]
    [InlineData("password=\u2039secret:API_KEY\u203aanother-value-1", true)]
    public void TheMarkOfAValueTakenOut_IsNoCredential_AndHidesNone(string line, bool holds) =>
        Assert.Equal(holds, SavedLines.HoldsCredential(line));

    /// <summary>A limit in real time answers for a thread that only waited its turn. The patterns need none: a line made to cost the most is still read to its end.</summary>
    [Fact]
    public void ThePatternsForSavedLines_HaveNoTimeLimit_AndReadAHostileLineQuickly()
    {
        const int length = 100_000;
        static string Of(string unit) => string.Concat(Enumerable.Repeat(unit, length / unit.Length));
        string[] noAnswer = [Of("pin "), Of("one-time "), Of("security code "), Of("pin ") + ":" + Of(" "), Of("password") + ":"];
        string[] noPrompt = ["(" + Of("a"), "PS C:" + Of("a"), "C:\\" + Of("a "), Of("a.-"), "a@" + Of("a."), "a@b:~/" + Of("a "), "[a@b " + Of("a "), "bash-5" + Of(".2")];

        NeverMatches(SavedLines.AnsweredPrompt(), noAnswer);
        NeverMatches(LastCommand.Prompt(), noPrompt);

        static void NeverMatches(Regex pattern, string[] lines)
        {
            Assert.Equal(Regex.InfiniteMatchTimeout, pattern.MatchTimeout);
            foreach (var line in lines)
            {
                var clock = Stopwatch.StartNew();
                Assert.False(pattern.IsMatch(line), line[..40]);
                PerfBudget.Check($"saved line: {line[..20]}", clock.Elapsed, TimeSpan.FromMilliseconds(100));
            }
        }
    }

    [Fact]
    public void WithoutRoomForTheRecord_FilesNothingLeadsTo_AreStillDeleted()
    {
        var screens = Saved("p-on-disk");
        screens.Save("p-nobodys", Marker, 1);
        Record("one", "boot-1").Write(Running("p-on-disk"));
        var full = new RestartRecord(_temp.File(RestartRecord.FileName), _ => false, _ => false, instanceId: "two", boot: new BootIdentity("boot-2", null, DateTimeOffset.UnixEpoch),
            time: _time, space: new DiskSpaceGuard(_temp.Path, 1024, "test writes", freeBytes: _ => 0));
        _time.Advance(RestartScreens.Unnamed + TimeSpan.FromMinutes(1));

        var leadsTo = full.Write(Running("p-new"), screens.Has)!;
        Assert.Equal(["p-new", "p-on-disk"], leadsTo.Order());
        screens.Sweep(leadsTo, ["p-new"]);

        Assert.Equal(screens.PathOf("p-on-disk"), Assert.Single(Files));
    }

    [Fact]
    public void ThePolicy_OnlyEverTurnsOff()
    {
        Assert.Equal(PolicyAnswer.None, OrganizationPolicy.Read("x", () => null, () => 1));
        Assert.Equal(PolicyAnswer.Off, OrganizationPolicy.Read("x", () => null, () => 0));
        Assert.Equal(PolicyAnswer.Off, OrganizationPolicy.Read("x", () => throw new UnauthorizedAccessException(), () => 0));
        Assert.Equal(PolicyAnswer.Unreadable, OrganizationPolicy.Read("x", () => throw new UnauthorizedAccessException(), () => null));
        Assert.Equal(PolicyAnswer.Unreadable, OrganizationPolicy.Read("x", () => "0", () => 1));
    }

    /// <summary>SIMULATED: the test's folder is called memory; <see cref="WhetherAFolderIsInMemory_IsReadOffItsMount"/> has the real rule.</summary>
    [SkippableFact]
    public void AKeyInMemory_OpensTheLinesForTheNextServer_AndGoesWhenTheyAreTurnedOff()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has a key of its own");
        var runtime = Directory.CreateDirectory(_temp.File("runtime")).FullName;
        RestartScreens Linux() => new(Dir, _temp.File("l.json"), new MemoryKeyProtector(runtime, _ => true), () => PolicyAnswer.None, _time);
        string[] Keys() => Directory.GetFiles(Path.Combine(runtime, MemoryKeyProtector.FolderName));
        var screens = Linux();
        Assert.True(screens.Begin());
        Assert.True(screens.State.UntilRestart);
        screens.Save("p-1", Marker, 1);
        Assert.Equal(Marker, Linux().Load("p-1"));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Assert.Single(Keys())));
        Assert.All(Directory.GetFiles(Dir), f => Assert.EndsWith(RestartScreens.Extension, f));

        File.Delete(Assert.Single(Keys()));
        Assert.Null(Linux().Load("p-1"));

        Linux().Set(false);
        Assert.Empty(Keys());

        // A server that can save nothing still deletes what one before it saved, once that is turned off.
        Linux().Set(true);
        Assert.True(screens.Begin());
        screens.Save("p-2", Marker, 1);
        Assert.NotEmpty(Files);
        File.WriteAllText(_temp.File("l.json"), """{"On":false}""");
        Assert.False(new RestartScreens(Dir, _temp.File("l.json"), null, () => PolicyAnswer.None, _time).Begin());
        Assert.Empty(Files);
        Assert.False(new RestartScreens(Dir, _temp.File("l.json"), new MemoryKeyProtector(runtime, _ => false), () => PolicyAnswer.None, _time).State.Supported);
        Assert.False(new MemoryKeyProtector(null, _ => true).IsOsProtected);
    }

    [Theory]
    [InlineData("/run/user/1000", true)]
    [InlineData("/run/user/1000/beagle-term-keys", true)]
    [InlineData("/run/user/10001", false)]
    [InlineData("/home/me", false)]
    [InlineData("/mem/over", false)]
    [InlineData("/with space/x", true)]
    public void WhetherAFolderIsInMemory_IsReadOffItsMount(string path, bool expected) =>
        Assert.Equal(expected, MemoryKeyProtector.IsInMemory(path, """
            22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw
            30 22 0:25 / /mem rw shared:5 - tmpfs tmpfs rw
            31 30 0:26 / /mem/over rw - tmpfs tmpfs rw
            32 30 8:2 / /mem/over rw - ext4 /dev/sdb rw
            40 22 0:30 / /run/user/1000 rw,nosuid shared:9 master:2 - tmpfs tmpfs rw,size=1k
            41 22 0:31 / /with\040space rw - tmpfs tmpfs rw
            """));

    [Fact]
    public void TheLastCommand_IsKeptWithTheLines_AlsoWhenItsOutputPushedItOut_AndNotOnceTheyAreCleared()
    {
        var screens = Saved(text: "bash-5.2$ make all\nbuilding");
        Assert.Equal("make all", Server().Read("p-1")!.Command);
        var output = string.Join('\n', Enumerable.Range(0, 600).Select(i => $"line {i}"));
        screens.Save("p-1", output, 2, running: true);
        Assert.Equal("make all", Server().Read("p-1")!.Command);
        screens.Save("p-1", "bash-5.2$ ", 1);
        Assert.Contains("line 599", Server().Load("p-1"), StringComparison.Ordinal);
        screens.Save("p-1", "bash-5.2$ ", 3);
        Assert.Null(Server().Read("p-1")!.Command);
    }

    [Fact]
    public void ATerminalOnlyTheLedgerNames_KeepsItsLines()
    {
        Saved();
        File.SetLastWriteTimeUtc(Assert.Single(Files), DateTime.UtcNow.AddHours(-1));
        new ShutdownLedger(_temp.File(ShutdownLedger.FileName), "old").Record(ShutdownPlanner.ActionReplace,
            [new LedgerTerminal("p-1", "idle", null, "bash") { PlainShell = true }, new LedgerTerminal("p-2", "working", null, "make")]);
        var named = new ShutdownLedger(_temp.File(ShutdownLedger.FileName), "new").ShellsToOpenAgain();
        Assert.Equal(["p-1"], named);
        Server().Sweep(named.ToHashSet(), []);
        Assert.Single(Files);
        Server().Sweep(new HashSet<string>(), []);
        Assert.Empty(Files);
    }

    [SkippableFact]
    public void OnWindows_TheKeyIsProtectedForThisUser()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows'");
        RestartScreens Real() => new(Dir, _temp.File("w.json"), new BeagleTerm.Secrets.DpapiKeyProtector(RestartScreens.KeyFileName), () => PolicyAnswer.None, _time);
        var screens = Real();
        Assert.True(screens.Begin());
        screens.Save("p-1", Marker, 1);
        Assert.Equal(Marker, Real().Load("p-1"));
        Assert.Equal(PolicyAnswer.None, OrganizationPolicy.Read("NoSuchValueInAnyPolicy"));
    }
}
