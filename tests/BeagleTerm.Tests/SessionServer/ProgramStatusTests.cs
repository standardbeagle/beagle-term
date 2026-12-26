using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;
using P = BeagleTerm.SessionServer.ProgramStatusProtocol;

namespace BeagleTerm.Tests.ProgramStatus;

/// <summary>
/// The Program Status Protocol (OSC 7501, rev 0.4) as the spec states it: syntax, keys, limits, discard rules.
/// Each test names the rule it holds the parser to.
/// </summary>
public class ProgramStatusProtocolTests
{
    internal static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
    private static string B64(byte[] b) => Convert.ToBase64String(b);

    private static P.Report? Report(string body) => P.Parse(body, Encoding.UTF8.GetByteCount(body) + 9) as P.Report;

    [Fact]
    public void TheSpecsOwnExample_Terraform()
    {
        var r = Report("state=blocked:kind=permission:app=terraform:msg=QXBwbHkgMyB0byBhZGQsIDEgdG8gY2hhbmdlLCAwIHRvIGRlc3Ryb3k/")!;
        Assert.Equal(new P.Report("blocked", null, "permission", null, "terraform", null,
            "Apply 3 to add, 1 to change, 0 to destroy?"), r);
    }

    [Fact]
    public void TheSpecsOwnExample_SeveralRecords()
    {
        var r = Report("state=working:id=us-east:title=VVMgRWFzdA==:progress=40:msg=UHVzaGluZyBpbWFnZQ==")!;
        Assert.Equal(new P.Report("working", "us-east", null, 40, null, "US East", "Pushing image"), r);
        Assert.Equal(new P.Report("clear", "us-east"), Report("state=clear:id=us-east"));
    }

    [Theory]
    [InlineData("?")]
    [InlineData(" ? ")]
    public void Query_IsFeatureDetection(string body) => Assert.IsType<P.Query>(P.Parse(body, 12));

    [Fact]
    public void QueryReply_StartsWithQuestionMark_AndNamesTheStatesAndKinds_AndNothingElse()
    {
        Assert.Equal("\u001b]7501;?:states=idle,working,done,blocked,error:kinds=permission,question,auth\u001b\\", P.QueryReply);
    }

    [Theory]
    [InlineData("app=claude")]          // state is required
    [InlineData("state=Working")]       // unknown (case-sensitive) state: ignored, never turned into idle
    [InlineData("state=paused")]        // a state from a later revision
    [InlineData("state=")]
    [InlineData("")]
    [InlineData("?:states=idle")]       // not a bare query, and no state
    public void NoOrUnknownState_IgnoresTheReport(string body) => Assert.Null(P.Parse(body, 64));

    [Theory]
    [InlineData("state=working:garbage")]       // no '='
    [InlineData("state=working:=x")]            // empty key
    [InlineData("state=working:App=cargo")]     // key outside [a-z]
    [InlineData("state=working:app=my app")]    // a byte outside the value set
    [InlineData("state=working:app=a;b")]
    [InlineData("state=working:msg=a b")]
    public void AMalformedPair_IsSkipped_TheRestApplies(string body)
    {
        var r = Report(body)!;
        Assert.Equal("working", r.State);
        Assert.Null(r.App);
        Assert.Null(r.Msg);
    }

    [Fact]
    public void WhitespaceAroundKeysAndValues_IsRemoved() =>
        Assert.Equal(new P.Report("working", App: "cargo"), Report(" state = working : app = cargo "));

    [Fact]
    public void ARepeatedKey_LastWins()
    {
        Assert.Equal("working", Report("state=idle:state=working")!.State);
        Assert.Equal("b", Report("state=idle:app=a:app=b")!.App);
    }

    [Fact]
    public void UnknownKeys_AreIgnored() =>
        Assert.Equal(new P.Report("idle"), Report("state=idle:future=1:colour=red"));

    [Fact]
    public void KeyLength_16IsAllowed_17DiscardsTheReport()
    {
        Assert.NotNull(Report("state=idle:" + new string('k', 16) + "=1"));
        Assert.Null(Report("state=idle:" + new string('k', 17) + "=1"));
    }

    [Fact]
    public void TheWholeSequence_IsCappedAt4096Bytes()
    {
        Assert.NotNull(P.Parse("state=idle", 4096));
        Assert.Null(P.Parse("state=idle", 4097));
        Assert.Null(P.Parse("?", 4097));
        // Through the OSC entry point the opener and terminator count: a 4092-byte payload is a 4096-byte sequence.
        var pad = ":x=" + new string('a', 4092 - "7501;state=idle".Length - 3);
        Assert.IsType<OscSignals.ProgramStatus>(OscSignals.Parse("7501;state=idle" + pad));
        Assert.Null(OscSignals.Parse("7501;state=idle" + pad + "a"));
    }

    [Theory]
    [InlineData("build")]
    [InlineData("build/test")]
    [InlineData("A-z_0.9+")]
    [InlineData("a/b/c/d/e/f/g/h")]                 // 8 levels
    public void AValidId_AddressesThatRecord(string id) => Assert.Equal(id, Report($"state=idle:id={id}")!.Id);

    [Theory]
    [InlineData("")]
    [InlineData("a//b")]
    [InlineData("/a")]
    [InlineData("a/")]
    [InlineData("a,b")]
    [InlineData("a=b")]
    [InlineData("a/b/c/d/e/f/g/h/i")]               // 9 levels
    [InlineData("a b")]                             // outside the value set: still never the root record
    public void AnInvalidId_IgnoresTheReport_NeverFallsBackToTheRoot(string id) =>
        Assert.Null(Report($"state=idle:id={id}"));

    [Fact]
    public void IdLimits_32PerSegment_128Total()
    {
        Assert.NotNull(Report("state=idle:id=" + new string('s', 32)));
        Assert.Null(Report("state=idle:id=" + new string('s', 33)));
        var id128 = string.Join('/', new string('a', 32), new string('b', 32), new string('c', 32), new string('d', 29));
        Assert.Equal(128, id128.Length);
        Assert.NotNull(Report("state=idle:id=" + id128));
        Assert.Null(Report("state=idle:id=" + id128 + "d"));
    }

    [Fact]
    public void NoId_IsTheRootRecord() => Assert.Null(Report("state=idle")!.Id);

    [Theory]
    [InlineData("state=blocked:kind=permission", "permission")]
    [InlineData("state=blocked:kind=question", "question")]
    [InlineData("state=blocked:kind=auth", "auth")]
    [InlineData("state=blocked:kind=telepathy", null)]   // unrecognised: absent
    [InlineData("state=working:kind=question", null)]    // only with blocked
    [InlineData("state=done:kind=permission", null)]
    public void Kind_OnlyWithBlocked_UnknownIsAbsent(string body, string? kind) => Assert.Equal(kind, Report(body)!.Kind);

    [Theory]
    [InlineData("state=working:progress=0", 0)]
    [InlineData("state=working:progress=40", 40)]
    [InlineData("state=working:progress=100", 100)]
    [InlineData("state=blocked:progress=60", 60)]
    [InlineData("state=working:progress=101", null)]
    [InlineData("state=working:progress=-1", null)]
    [InlineData("state=working:progress=5.5", null)]
    [InlineData("state=working:progress=abc", null)]
    [InlineData("state=working:progress=", null)]
    [InlineData("state=working", null)]                   // absent: indeterminate
    [InlineData("state=done:progress=50", null)]          // only with working / blocked
    [InlineData("state=idle:progress=50", null)]
    public void Progress_IsAnInteger0To100_WithWorkingOrBlocked(string body, int? progress) =>
        Assert.Equal(progress, Report(body)!.Progress);

    [Fact]
    public void App_OutsideItsSet_IsAbsent_OverItsLimit_DiscardsTheReport()
    {
        Assert.Equal("claude-code", Report("state=idle:app=claude-code")!.App);
        var r = Report("state=idle:app=a,b")!;      // in the value set, not the app set
        Assert.Null(r.App);
        Assert.Null(Report("state=idle:app=a/b")!.App);
        Assert.NotNull(Report("state=idle:app=" + new string('a', 32)));
        Assert.Null(Report("state=idle:app=" + new string('a', 33)));
    }

    [Fact]
    public void TitleAndMsg_AreBase64Utf8_PaddingOptional()
    {
        Assert.Equal("Héllo ✓", Report("state=idle:msg=" + B64("Héllo ✓"))!.Msg);
        Assert.Equal("ab", Report("state=idle:title=" + B64("ab").TrimEnd('='))!.Title);
        Assert.Null(Report("state=idle:msg=")!.Msg); // empty is absent
    }

    [Theory]
    [InlineData("abc=d")]       // '=' only as padding
    [InlineData("A")]           // impossible length
    [InlineData("ab-_")]        // URL-safe alphabet is not standard base64
    [InlineData("YQ===")]       // too much padding
    public void BadBase64_DiscardsTheWholeReport(string value) => Assert.Null(Report("state=idle:app=x:msg=" + value));

    [Fact]
    public void InvalidUtf8_DiscardsTheWholeReport() => Assert.Null(Report("state=idle:msg=" + B64([0xC3, 0x28])));

    [Theory]
    [InlineData("line one\nline two")]
    [InlineData("tab\there")]
    [InlineData("nul\0")]
    [InlineData("esc\u001b[31m")]
    [InlineData("del\u007f")]
    [InlineData("c1\u0085")]
    [InlineData("csi\u009b")]
    public void AControlCharacter_DiscardsTheWholeReport(string text)
    {
        Assert.Null(Report("state=done:msg=" + B64(text)));
        Assert.Null(Report("state=done:title=" + B64(text)));
    }

    [Fact]
    public void MsgLimits_2732Encoded_2048Decoded()
    {
        Assert.NotNull(Report("state=idle:msg=" + B64(new string('m', 2048))));
        // 2049 bytes encode to 2732 characters: within the encoded cap, over the decoded one.
        var over = B64(new string('m', 2049));
        Assert.Equal(2732, over.Length);
        Assert.Null(Report("state=idle:msg=" + over));
        Assert.Null(Report("state=idle:msg=" + new string('A', 2733)));
    }

    [Fact]
    public void TitleLimits_256Encoded_192Decoded()
    {
        Assert.NotNull(Report("state=idle:title=" + B64(new string('t', 192))));
        Assert.Null(Report("state=idle:title=" + B64(new string('t', 193))));
        Assert.Null(Report("state=idle:title=" + new string('A', 260)));
    }

    [Fact]
    public void AnOverLimitValue_DiscardsTheReport_EvenWhenALaterRepeatIsFine() =>
        Assert.Null(Report("state=idle:app=" + new string('a', 40) + ":app=ok"));

    [Fact]
    public void BidiOverridesAndInvisibleFormatting_AreDisarmed()
    {
        Assert.Equal("evil.exe", Report("state=done:msg=" + B64("\u202eevil\u200b.exe\u2066"))!.Msg);
        Assert.Equal("a b", Report("state=done:msg=" + B64("a\u2028b"))!.Msg);
        // ZWJ is how emoji sequences are spelled, and stays.
        Assert.Equal("👩\u200d💻", Report("state=done:msg=" + B64("👩\u200d💻"))!.Msg);
    }

    [Fact]
    public void Markup_IsKeptAsText_NeverInterpreted() =>
        Assert.Equal("<b>hi</b>", Report("state=done:msg=" + B64("<b>hi</b>"))!.Msg);

    [Fact]
    public void Clear_WithAndWithoutId()
    {
        Assert.Equal(new P.Report("clear"), Report("state=clear"));
        Assert.Equal(new P.Report("clear", "a/b"), Report("state=clear:id=a/b"));
        Assert.Null(Report("state=clear:id=a//b"));
    }
}

/// <summary>The record set: replacement, ids, clear, inheritance, the LRU cap and the lifecycle drops.</summary>
public class ProgramStatusSetTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static P.Report R(string body) => (P.Report)P.Parse(body, 64)!;

    private static ProgramStatusRecord? Get(ProgramStatusSet set, string? id) =>
        set.Snapshot.FirstOrDefault(v => v.Record.Id == id)?.Record;

    [Fact]
    public void EachReport_ReplacesItsRecordCompletely()
    {
        var set = new ProgramStatusSet();
        set.Apply(R("state=working:app=brew:msg=" + ProgramStatusProtocolTests.B64("Installing")), T0);
        set.Apply(R("state=done"), T0.AddSeconds(1));
        var root = Get(set, null)!;
        Assert.Equal("done", root.State);
        Assert.Null(root.App);
        Assert.Null(root.Msg);
        Assert.Single(set.Snapshot);
    }

    [Fact]
    public void ChildrenCoexistWithTheRoot_AndInheritItsApp()
    {
        var set = new ProgramStatusSet();
        set.Apply(R("state=working:app=deploy"), T0);
        set.Apply(R("state=blocked:kind=permission:id=eu-west"), T0);
        set.Apply(R("state=working:id=us-east/push"), T0);  // its parent does not have to exist
        set.Apply(R("state=working:id=tools:app=tman"), T0);
        set.Apply(R("state=working:id=tools/test"), T0);
        var s = set.Snapshot;
        Assert.Equal([null, "eu-west", "tools", "tools/test", "us-east/push"], s.Select(v => v.Record.Id));
        Assert.Equal("deploy", s[1].EffectiveApp);
        Assert.Null(s[1].Record.App);          // the record keeps only what its report said
        Assert.Equal("tman", s[3].EffectiveApp); // nearest ancestor with one
        Assert.Equal("deploy", s[4].EffectiveApp);
    }

    [Fact]
    public void Clear_RemovesTheRecordAndEverythingBeneathIt_NotASiblingThatSharesAPrefix()
    {
        var set = new ProgramStatusSet();
        foreach (var id in new[] { "build", "build/test", "build/test/unit", "builder" })
            set.Apply(R($"state=working:id={id}"), T0);
        set.Apply(R("state=idle"), T0);
        set.Apply(R("state=clear:id=build"), T0);
        Assert.Equal([null, "builder"], set.Snapshot.Select(v => v.Record.Id));
        set.Apply(R("state=clear"), T0);
        Assert.Empty(set.Snapshot);
    }

    [Fact]
    public void TheCap_EvictsTheLeastRecentlyUpdated()
    {
        var set = new ProgramStatusSet(64);
        for (var i = 0; i < 64; i++) set.Apply(R($"state=working:id=r{i}"), T0);
        set.Apply(R("state=done:id=r0"), T0); // updated: no longer the least recent
        set.Apply(R("state=working:id=new"), T0);
        Assert.Equal(64, set.Count);
        Assert.NotNull(Get(set, "r0"));
        Assert.Null(Get(set, "r1"));
        Assert.NotNull(Get(set, "new"));
    }

    [Fact]
    public void TheDefaultCap_Is256_AndAtLeast64IsAlwaysHeld()
    {
        Assert.Equal(256, ProgramStatusSet.Capacity);
        var set = new ProgramStatusSet();
        for (var i = 0; i < 300; i++) set.Apply(R($"state=working:id=r{i}"), T0);
        Assert.Equal(256, set.Count);
        // A lower cap than the spec's minimum of 64 is raised to it.
        var small = new ProgramStatusSet(8);
        for (var i = 0; i < 70; i++) small.Apply(R($"state=working:id=r{i}"), T0);
        Assert.Equal(64, small.Count);
    }

    [Fact]
    public void ExitOrPrompt_DropsWorkingBlockedAndIdle_DoneAndErrorSurvive()
    {
        var set = new ProgramStatusSet();
        set.Apply(R("state=working"), T0);
        set.Apply(R("state=blocked:id=b"), T0);
        set.Apply(R("state=idle:id=i"), T0);
        set.Apply(R("state=done:id=d"), T0);
        set.Apply(R("state=error:id=e"), T0);
        Assert.True(set.DropTransient());
        Assert.Equal(["d", "e"], set.Snapshot.Select(v => v.Record.Id));
        Assert.False(set.DropTransient());
    }

    [Fact]
    public void Reset_RemovesEveryRecord_AndUnmutesTheAliases()
    {
        var set = new ProgramStatusSet();
        set.Apply(R("state=done"), T0);
        Assert.True(set.AliasesMuted);
        Assert.True(set.Reset());
        Assert.Empty(set.Snapshot);
        Assert.False(set.AliasesMuted);
    }

    [Fact]
    public void ARealReport_MutesTheAliases_UntilAFullReset()
    {
        var set = new ProgramStatusSet();
        Assert.True(set.ApplyAlias(ProgramStatusActivity.FromConEmuProgress("normal", 30), P.SourceOsc94, T0, carriesProgress: true));
        set.Apply(R("state=blocked:kind=question:msg=" + ProgramStatusProtocolTests.B64("Which branch?")), T0);
        Assert.False(set.ApplyAlias(ProgramStatusActivity.FromConEmuProgress("normal", 60), P.SourceOsc94, T0, carriesProgress: true));
        Assert.False(set.ApplyStatusAlias("compiling", T0));
        var root = Get(set, null)!;
        Assert.Equal(("blocked", "question", "Which branch?"), (root.State, root.Kind, root.Msg)); // kind and msg not wiped
        set.Reset();
        Assert.True(set.ApplyAlias(ProgramStatusActivity.FromConEmuProgress("normal", 60), P.SourceOsc94, T0, carriesProgress: true));
    }

    [Fact]
    public void Aliases_UpdateWhatTheyCarry_AndKeepTheRest()
    {
        var set = new ProgramStatusSet();
        set.ApplyStatusAlias("compiling 3/10", T0);
        Assert.Equal(("idle", "compiling 3/10"), (Get(set, null)!.State, Get(set, null)!.Msg));
        set.ApplyAlias(ProgramStatusActivity.FromConEmuProgress("normal", 30), P.SourceOsc94, T0, carriesProgress: true);
        var root = Get(set, null)!;
        Assert.Equal(("working", 30, "compiling 3/10"), (root.State, root.Progress, root.Msg));
        set.ApplyAlias(ProgramStatusActivity.FromBeagleState("working", null), P.SourceBeagleState, T0, carriesProgress: false);
        Assert.Equal(30, Get(set, null)!.Progress); // BeagleState says nothing of progress
        set.ApplyAlias(ProgramStatusActivity.FromConEmuProgress("clear", null), P.SourceOsc94, T0, carriesProgress: true);
        Assert.Empty(set.Snapshot);
    }

    [Fact]
    public void AnEmptyStatus_RemovesARecordThatOnlyHeldAStatus()
    {
        var set = new ProgramStatusSet();
        set.ApplyStatusAlias("ready on :3000", T0);
        Assert.True(set.ApplyStatusAlias("", T0));
        Assert.Empty(set.Snapshot);
        Assert.False(set.ApplyStatusAlias("", T0));
    }

    [Fact]
    public void TheSnapshot_IsTheSameObjectUntilTheSetChanges()
    {
        var set = new ProgramStatusSet();
        set.Apply(R("state=working"), T0);
        var a = set.Snapshot;
        Assert.Same(a, set.Snapshot);
        set.Apply(R("state=working:id=x"), T0);
        Assert.NotSame(a, set.Snapshot);
    }

    [Theory]
    [InlineData("normal", 40, "working", 40)]
    [InlineData("paused", 40, "working", 40)]
    [InlineData("indeterminate", null, "working", null)]
    [InlineData("error", 90, "error", null)]
    public void Osc9_4_MapsToTheRootRecord(string conEmu, int? pct, string state, int? progress)
    {
        var r = ProgramStatusActivity.FromConEmuProgress(conEmu, pct);
        Assert.Equal((state, progress), (r.State, r.Progress));
    }
}

/// <summary>Records in the ONE activity vocabulary, and their precedence (ProgramStatusActivity).</summary>
public class ProgramStatusActivityTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(1);

    private static ProgramStatusSet Set(params string[] bodies)
    {
        var set = new ProgramStatusSet();
        var t = T0;
        foreach (var b in bodies) set.Apply((P.Report)P.Parse(b, 64)!, t = t.AddMilliseconds(10));
        return set;
    }

    private static string M(string s) => ProgramStatusProtocolTests.B64(s);

    [Fact]
    public void Blocked_IsNeedsInput_NamingTheKind()
    {
        var v = ProgramStatusActivity.Decide(Set("state=blocked:kind=permission:app=terraform:msg=" + M("Apply?")).Snapshot, null, Grace)!.Value.Verdict;
        Assert.Equal(("needs-input", "Apply?"), (v.State, v.Evidence));
        Assert.Equal("claude has a question",
            ProgramStatusActivity.Decide(Set("state=blocked:kind=question:app=claude").Snapshot, null, Grace)!.Value.Verdict.Evidence);
        Assert.Equal("Sign-in: Password required",
            ProgramStatusActivity.Decide(Set("state=blocked:kind=auth:msg=" + M("Password required")).Snapshot, null, Grace)!.Value.Verdict.Evidence);
        Assert.Equal("claude needs your input",
            ProgramStatusActivity.Decide(Set("state=blocked:app=claude").Snapshot, null, Grace)!.Value.Verdict.Evidence);
    }

    [Theory]
    [InlineData("permission", "trust this folder", "Trust this folder?")]
    [InlineData("permission", "run npm test", "Run npm test?")]
    [InlineData("permission", "Apply 3 to add?", "Apply 3 to add?")]
    [InlineData("question", "which database?", "Which database?")]
    // Not an act and not a question: the kind says what is wanted, and the program's words stay as they are.
    [InlineData("permission", "npm test", "Permission: npm test")]
    [InlineData("permission", "make install", "Permission: make install")]
    [InlineData("permission", "Claude needs your permission to use Bash", "Permission: Claude needs your permission to use Bash")]
    [InlineData("permission", "Use of the network was requested.", "Permission: Use of the network was requested.")]
    [InlineData("permission", "trust", "Permission: trust")]
    [InlineData("permission", "?", "Permission: ?")]
    [InlineData("question", "use the first one", "Question: use the first one")]
    [InlineData("auth", "password?", "Sign-in: password?")]
    public void Blocked_SaysTheQuestionItself_WhereTheRecordHoldsOne(string kind, string msg, string evidence) =>
        Assert.Equal(evidence, ProgramStatusActivity.Decide(Set($"state=blocked:kind={kind}:app=claude:msg={M(msg)}").Snapshot, null, Grace)!.Value.Verdict.Evidence);

    [Fact]
    public void ALongQuestion_IsCutToTheBound_AndStillReadsAsACutQuestion()
    {
        var said = ProgramStatusActivity.Decide(Set("state=blocked:kind=permission:msg=" + M("run " + new string('x', 200))).Snapshot, null, Grace)!.Value.Verdict.Evidence!;
        Assert.Equal(ManagedProcess.MaxReportedEvidenceChars, said.Length);
        Assert.StartsWith("Run xxx", said);
        Assert.EndsWith("x…?", said);
    }

    [Fact]
    public void ABlockedChild_IsTheUsersTurn_WhileTheRootIsIdle()
    {
        var v = ProgramStatusActivity.Decide(Set("state=idle", "state=blocked:id=worker:kind=question:msg=" + M("Which?")).Snapshot, null, Grace)!.Value.Verdict;
        Assert.Equal("needs-input", v.State);
    }

    [Fact]
    public void Blocked_HoldsThroughOutput_UntilReplaced()
    {
        var set = Set("state=blocked:kind=permission");
        Assert.Equal("needs-input", ProgramStatusActivity.Decide(set.Snapshot, T0.AddMinutes(5), Grace)!.Value.Verdict.State);
    }

    [Fact]
    public void Working_IsWorking_EvenWithOutputAfterIt()
    {
        var set = Set("state=working:progress=40:msg=" + M("Pushing image"));
        var v = ProgramStatusActivity.Decide(set.Snapshot, T0.AddMinutes(5), Grace)!.Value.Verdict;
        Assert.Equal(("working", "Pushing image"), (v.State, v.Evidence));
    }

    [Fact]
    public void TheRoot_SpeaksForAWorkingProgram_OverAChild()
    {
        var set = Set("state=working:msg=" + M("Deploying"), "state=working:id=us-east:msg=" + M("Pushing"));
        Assert.Equal("Deploying", ProgramStatusActivity.Decide(set.Snapshot, null, Grace)!.Value.Verdict.Evidence);
    }

    [Theory]
    [InlineData("state=idle", null)]
    [InlineData("state=done:msg=VXBncmFkZWQgMTIgcGFja2FnZXM=", "Upgraded 12 packages")]
    [InlineData("state=error:msg=cnN5bmMgZmFpbGVk", "Failed: rsync failed")]
    [InlineData("state=error", "Failed")]
    public void IdleDoneAndError_AreIdle_WithTheResult(string body, string? evidence)
    {
        var v = ProgramStatusActivity.Decide(Set(body).Snapshot, null, Grace)!.Value.Verdict;
        Assert.Equal(("idle", evidence), (v.State, v.Evidence));
    }

    [Fact]
    public void AResult_DecidesOnlyWhileFresh_ThenTheScreenDoes()
    {
        var set = Set("state=done:msg=" + M("built"));
        var at = set.Snapshot[0].Record.UpdatedAt;
        Assert.NotNull(ProgramStatusActivity.Decide(set.Snapshot, at + TimeSpan.FromMilliseconds(500), Grace));
        Assert.Null(ProgramStatusActivity.Decide(set.Snapshot, at + TimeSpan.FromSeconds(3), Grace));
    }

    [Fact]
    public void NoRecords_SayNothing() => Assert.Null(ProgramStatusActivity.Decide(new ProgramStatusSet().Snapshot, null, Grace));

    [Fact]
    public void TheWire_IsThePublicShape()
    {
        var set = Set("state=working:app=deploy", "state=blocked:id=eu:kind=permission:title=" + M("EU") + ":msg=" + M("Approve?"));
        var json = JsonSerializer.Serialize(ProgramStatusActivity.Wire(set.Snapshot));
        using var doc = JsonDocument.Parse(json);
        var child = doc.RootElement[1];
        Assert.Equal("eu", child.GetProperty("id").GetString());
        Assert.Equal("blocked", child.GetProperty("state").GetString());
        Assert.Equal("permission", child.GetProperty("kind").GetString());
        Assert.Equal("deploy", child.GetProperty("app").GetString()); // inherited
        Assert.Equal("EU", child.GetProperty("title").GetString());
        Assert.Equal("Approve?", child.GetProperty("msg").GetString());
        Assert.Equal("osc7501", child.GetProperty("source").GetString());
        Assert.True(child.GetProperty("at").GetInt64() > 0);
        Assert.Equal(JsonValueKind.Null, doc.RootElement[0].GetProperty("id").ValueKind);
        Assert.Null(ProgramStatusActivity.Wire(new ProgramStatusSet().Snapshot));
    }
}

/// <summary>Through a live process: the escape sequences, the lifecycle hooks, the reply, the push and the event.</summary>
public class ProgramStatusProcessTests
{
    /// <summary>A PTY fed by the test; what the daemon writes back is captured.</summary>
    private sealed class FeedablePty : IPtyConnection
    {
        private readonly ConcurrentQueue<byte[]?> _q = new();
        private readonly SemaphoreSlim _n = new(0);
        private volatile bool _ended;
        public Stream ReaderStream { get; }
        public LockedStream Written { get; } = new();
        public Stream WriterStream => Written;
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public FeedablePty() => ReaderStream = new Reader(this);
        public void Feed(string s) { _q.Enqueue(Encoding.UTF8.GetBytes(s)); _n.Release(); }
        /// <summary>The program exits: EOF, and an exit the tracker can read.</summary>
        public void End() { _ended = true; _q.Enqueue(null); _n.Release(); }
        public bool WaitForExit(int ms) => _ended;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class Reader(FeedablePty p) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await p._n.WaitAsync(ct);
                p._q.TryDequeue(out var chunk);
                if (chunk is null) return 0;
                chunk.CopyTo(b); return chunk.Length;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    internal sealed class LockedStream : Stream
    {
        private readonly MemoryStream _inner = new();
        public string Text { get { lock (_inner) return Encoding.UTF8.GetString(_inner.ToArray()); } }
        public override void Write(byte[] buffer, int offset, int count) { lock (_inner) _inner.Write(buffer, offset, count); }
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override void Flush() { } public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0; public override void SetLength(long v) { }
    }

    private sealed record Rig(ActivityPublisher Pub, FeedablePty Pty, MemoryStream Sink, ManagedProcess Proc, EventBus Bus);

    private static Rig Make(string command = "bash", string id = "p1")
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var bus = new EventBus();
        var handler = new ProcessRpcHandler(new(), clients) { Bus = bus };
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client.Id] = client;
        var pty = new FeedablePty();
        var model = new ProcessModel
        {
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        };
        // Nothing runs under a fake (pid 1 would "find" the developer's own agents).
        var proc = new ManagedProcess(model, pty, onExited: null) { ProcessTable = () => [] };
        proc.AttachAndStartReading(null);
        handler.SeedProcessForTest(proc);
        handler.SeedOwnerForTest(id, client.Id);
        return new Rig(new ActivityPublisher(handler) { Bus = bus }, pty, sink, proc, bus);
    }

    private static string Osc(string payload, string st = "\u001b\\") => $"\u001b]{payload}{st}";
    private static string M(string s) => ProgramStatusProtocolTests.B64(s);

    /// <summary>Feeds, then a marker report, and waits (bounded) until the marker is applied: everything before it is.</summary>
    private static async Task FeedAndSettle(Rig rig, string bytes)
    {
        rig.Pty.Feed(bytes + Osc("7501;state=done:id=zz-marker"));
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until; await Task.Delay(5))
            if (rig.Proc.ProgramStatus.Any(v => v.Record.Id == "zz-marker")) break;
        Assert.Contains(rig.Proc.ProgramStatus, v => v.Record.Id == "zz-marker");
        rig.Pty.Feed(Osc("7501;state=clear:id=zz-marker"));
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until; await Task.Delay(5))
            if (!rig.Proc.ProgramStatus.Any(v => v.Record.Id == "zz-marker")) break;
    }

    /// <summary>A service's screen is never read for a state (docs/features/services.md): only its own report counts.</summary>
    [Fact]
    public async Task AService_IsOnlyWhatItSays_NeverWhatItsScreenLooksLike()
    {
        const string screen = "\u001b[2J\u001b[HDo you want to proceed?\r\n\u276f 1. Yes\r\n  2. No\r\n\r\nEsc to cancel\r\n";
        var plain = Make("claude", "p-plain");
        await FeedAndSettle(plain, screen);
        Assert.Equal("needs-input", plain.Proc.CurrentActivity(DateTime.UtcNow.AddMinutes(1))!.State);

        var service = Make("claude", "p-service");
        service.Proc.IsService = true;
        await FeedAndSettle(service, screen);
        Assert.Equal(ActivityClassifier.Unknown, service.Proc.CurrentActivity(DateTime.UtcNow)!.State);
        await FeedAndSettle(service, Osc("7501;state=blocked:kind=question:msg=" + M("Which branch?")));
        Assert.Equal(("needs-input", "Which branch?"),
            service.Proc.CurrentActivity(DateTime.UtcNow.AddMinutes(1)) is { } v ? (v.State, v.Evidence) : default);

        // The copy that asked has ended and another runs in its terminal; what that one says stands.
        var asked = Assert.Single(service.Proc.ProgramStatus).Record.UpdatedAt;
        service.Proc.ForgetSaidUntil(asked.AddTicks(-1));
        Assert.Single(service.Proc.ProgramStatus);
        service.Proc.ForgetSaidUntil(asked);
        Assert.Empty(service.Proc.ProgramStatus);
    }

    [Fact]
    public void AGuessMadeBefore_IsNotShown_OnceItIsAService()
    {
        var rig = Make("claude", "p-guessed");
        rig.Proc.SetInferredStatus(new BeagleTerm.SessionServer.StateSummary.InferredStatus(
            BeagleTerm.SessionServer.StateSummary.InferredStatus.NeedsInput, "Which one?", DateTime.UtcNow, "test"), rig.Proc.AnswersRead);
        Assert.NotNull(rig.Proc.CurrentSurface().Inferred);
        rig.Proc.IsService = true;
        Assert.Null(rig.Proc.CurrentSurface().Inferred);
    }

    private static IEnumerable<string?> Ids(Rig rig) => rig.Proc.ProgramStatus.Select(v => v.Record.Id);

    /// <summary>
    /// agy has no prompt rules here; it says where it is over OSC 7501. That statement is the agent's own word, so a
    /// message, a phone's input and the restart's continuation may go in at its idle — they were refused "no prompt
    /// rules for agy" (msg.ping skipped, auto-continue gave up), though agy had said it was at its prompt.
    /// </summary>
    [Fact]
    public async Task AnAgyIdleStatedOverOsc7501_IsItsOwnWord_AndOpensItsPrompt()
    {
        var id = "p-agy-" + Guid.NewGuid().ToString("N")[..8];
        var rig = Make("agy", id);
        ProcessTokens.Issue(id);
        try
        {
            Assert.Equal("agy", rig.Proc.DetectedAgent);
            var guessed = rig.Proc.CurrentActivity(DateTime.UtcNow)!;
            Assert.False(ActivityClassifier.IsOwnWord(guessed));
            Assert.Equal(InputOutcome.NoPromptRules, TerminalInputWriter.Precheck(rig.Proc, InputPolicy.MailboxPing)?.Reason);

            await FeedAndSettle(rig, Osc("7501;state=working:app=antigravity"));
            var working = rig.Proc.CurrentActivity(DateTime.UtcNow)!;
            Assert.Equal(ActivityClassifier.Working, working.State);
            Assert.Equal(InputOutcome.Busy, TerminalInputWriter.Precheck(rig.Proc, InputPolicy.MailboxPing)?.Reason);

            await FeedAndSettle(rig, Osc("7501;state=idle:app=antigravity"));
            var idle = rig.Proc.CurrentActivity(DateTime.UtcNow)!;
            Assert.Equal(ActivityClassifier.Idle, idle.State);
            Assert.True(ActivityClassifier.IsOwnWord(idle));
            Assert.Null(TerminalInputWriter.Precheck(rig.Proc, InputPolicy.MailboxPing));
        }
        finally { ProcessTokens.Revoke(id); }
    }

    [Theory]
    [InlineData("\u001b\\")]
    [InlineData("\u0007")]
    public async Task TheQuery_IsAnsweredOnThePtysInput_WithTheReplyAlone(string st)
    {
        var rig = Make();
        rig.Pty.Feed(Osc("7501;?", st));
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && rig.Pty.Written.Text.Length == 0;) await Task.Delay(5);
        Assert.Equal(P.QueryReply, rig.Pty.Written.Text);
    }

    [Fact]
    public async Task AReport_IsNeverWrittenBack()
    {
        var rig = Make();
        await FeedAndSettle(rig, Osc("7501;state=blocked:kind=question:id=q:msg=" + M("secret")));
        Assert.Equal("", rig.Pty.Written.Text);
    }

    [Fact]
    public async Task FullReset_RemovesEveryRecord_SoftResetAndAltScreenDoNot()
    {
        var rig = Make();
        await FeedAndSettle(rig, Osc("7501;state=done:msg=" + M("built")) + Osc("7501;state=working:id=w"));
        Assert.Equal([null, "w"], Ids(rig));

        await FeedAndSettle(rig, "\u001b[!p");                      // DECSTR
        await FeedAndSettle(rig, "\u001b[?1049hfull screen\u001b[?1049l"); // alternate screen in and out
        await FeedAndSettle(rig, "\u001b[?47h\u001b[?47l");
        Assert.Equal([null, "w"], Ids(rig));

        rig.Pty.Feed("\u001bc");                                    // RIS
        await FeedAndSettle(rig, "");
        Assert.Empty(rig.Proc.ProgramStatus);
    }

    [Fact]
    public async Task ANewShellPrompt_DropsWorkingBlockedAndIdle_KeepsDoneAndError()
    {
        var rig = Make();
        await FeedAndSettle(rig, Osc("7501;state=working") + Osc("7501;state=blocked:id=b") + Osc("7501;state=idle:id=i")
            + Osc("7501;state=done:id=d") + Osc("7501;state=error:id=e"));
        await FeedAndSettle(rig, Osc("133;A"));
        Assert.Equal(["d", "e"], Ids(rig));
    }

    [Fact]
    public async Task ProcessExit_DropsWorkingAndBlocked_TheDoneLeftBehindSurvives()
    {
        var rig = Make("make");
        await FeedAndSettle(rig, Osc("7501;state=working:id=build") + Osc("7501;state=blocked:id=ask"));
        // The program's last words, then it exits: the report is applied before the exit drops anything.
        rig.Pty.Feed(Osc("7501;state=done:app=make:msg=" + M("Built 3 targets")));
        rig.Pty.End();
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && Ids(rig).Count() != 1;) await Task.Delay(10);
        var left = Assert.Single(rig.Proc.ProgramStatus);
        Assert.Equal(("done", "Built 3 targets"), (left.Record.State, left.Record.Msg));
    }

    [Fact]
    public async Task ADiscardedReport_TouchesNothing()
    {
        var rig = Make();
        await FeedAndSettle(rig, Osc("7501;state=working:app=cargo:msg=" + M("Compiling")));
        await FeedAndSettle(rig, Osc("7501;state=done:msg=" + M("bad\nline")));   // control character
        await FeedAndSettle(rig, Osc("7501;state=done:id=a//b"));                 // bad id
        var root = Assert.Single(rig.Proc.ProgramStatus).Record;
        Assert.Equal(("working", "cargo", "Compiling"), (root.State, root.App, root.Msg));
    }

    [Fact]
    public async Task BeagleState_AndOsc7501_AreTheSameRecordAndTheSameVerdict()
    {
        var legacy = Make();
        var modern = Make();
        legacy.Pty.Feed(Osc("1337;BeagleState=needs-input;Approve the deploy?", "\u0007"));
        modern.Pty.Feed(Osc("7501;state=blocked:msg=" + M("Approve the deploy?")));
        for (var until = DateTime.UtcNow + TestTimeouts.Hang;
             DateTime.UtcNow < until && (legacy.Proc.ProgramStatus.Count == 0 || modern.Proc.ProgramStatus.Count == 0);)
            await Task.Delay(5);
        var a = Assert.Single(legacy.Proc.ProgramStatus).Record;
        var b = Assert.Single(modern.Proc.ProgramStatus).Record;
        Assert.Equal((a.Id, a.State, a.Kind, a.Msg), (b.Id, b.State, b.Kind, b.Msg));
        Assert.Equal(("beagle-state", "osc7501"), (a.Source, b.Source));
        var now = DateTime.UtcNow;
        var va = legacy.Proc.CurrentActivity(now)!;
        var vb = modern.Proc.CurrentActivity(now)!;
        Assert.Equal((va.State, va.Evidence), (vb.State, vb.Evidence));
        Assert.Equal(("needs-input", "Approve the deploy?"), (va.State, va.Evidence));
    }

    [Fact]
    public async Task Osc9_4_AndOsc7501Working_AreTheSameRecord()
    {
        var legacy = Make();
        var modern = Make();
        legacy.Pty.Feed(Osc("9;4;1;40", "\u0007"));
        modern.Pty.Feed(Osc("7501;state=working:progress=40"));
        for (var until = DateTime.UtcNow + TestTimeouts.Hang;
             DateTime.UtcNow < until && (legacy.Proc.ProgramStatus.Count == 0 || modern.Proc.ProgramStatus.Count == 0);)
            await Task.Delay(5);
        var a = Assert.Single(legacy.Proc.ProgramStatus).Record;
        var b = Assert.Single(modern.Proc.ProgramStatus).Record;
        Assert.Equal((a.Id, a.State, a.Progress), (b.Id, b.State, b.Progress));
        Assert.Equal("working", legacy.Proc.CurrentActivity(DateTime.UtcNow)!.State);
        // The legacy surface still answers too: the card of an older window keeps working.
        Assert.Equal(("normal", 40), (legacy.Proc.CurrentSurface().ProgressState, legacy.Proc.CurrentSurface().Progress));
    }

    [Fact]
    public async Task Osc9_4_StopsMapping_OnceTheProgramSpeaks7501_UntilAFullReset()
    {
        var rig = Make();
        await FeedAndSettle(rig, Osc("7501;state=blocked:kind=permission:msg=" + M("Apply?")) + Osc("9;4;1;40", "\u0007"));
        var root = Assert.Single(rig.Proc.ProgramStatus).Record;
        Assert.Equal(("blocked", "permission", "Apply?"), (root.State, root.Kind, root.Msg));

        rig.Pty.Feed("\u001bc");
        await FeedAndSettle(rig, Osc("9;4;1;70", "\u0007"));
        Assert.Equal(70, Assert.Single(rig.Proc.ProgramStatus).Record.Progress);
    }

    [Fact]
    public async Task ABeagleStateAlias_LivesUnderItsOwnContract_UntilTheUserTypes()
    {
        var rig = Make();
        await FeedAndSettle(rig, Osc("1337;BeagleState=needs-input;Allow edit?", "\u0007"));
        Assert.Single(rig.Proc.ProgramStatus);
        rig.Proc.WriteInput(Convert.ToBase64String("y"u8.ToArray()), fromUser: true);
        Assert.Empty(rig.Proc.ProgramStatus);
    }

    [Fact]
    public async Task An7501Blocked_IsNotClearedByTyping_TheProgramReplacesIt()
    {
        var rig = Make();
        await FeedAndSettle(rig, Osc("7501;state=blocked:kind=question:msg=" + M("Name?")));
        rig.Proc.WriteInput(Convert.ToBase64String("bob"u8.ToArray()), fromUser: true);
        Assert.Equal("blocked", Assert.Single(rig.Proc.ProgramStatus).Record.State);
    }

    [Fact]
    public async Task BecomingAService_AndNoLongerBeingOne_IsNewsOnTheActivityPush()
    {
        var rig = Make();
        await FeedAndSettle(rig, Osc("7501;state=working:app=deploy"));
        foreach (var service in new[] { false, true, false })
        {
            rig.Proc.IsService = service;
            rig.Pub.Poll(DateTime.UtcNow);
            await EventWaiters.WaitForConditionAsync(
                () => Sent(rig.Sink, "process.activity").LastOrDefault() is { ValueKind: JsonValueKind.Object } e
                    && e.GetProperty("params").GetProperty("service").GetBoolean() == service,
                TestTimeouts.Hang);
        }
    }

    [Fact]
    public async Task TheRecords_RideTheActivityPush_AndAreAnEventOnTheBus()
    {
        var rig = Make();
        await FeedAndSettle(rig, Osc("7501;state=working:app=deploy:msg=" + M("Deploying"))
            + Osc("7501;state=blocked:kind=question:id=eu-west:title=" + M("EU West") + ":msg=" + M("Which region?")));

        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        JsonElement? push = null;
        while (DateTime.UtcNow < deadline && push is null)
        {
            rig.Pub.Poll(DateTime.UtcNow);
            push = Sent(rig.Sink, "process.activity").Select(e => (JsonElement?)e).LastOrDefault();
            await Task.Delay(10);
        }
        var p = push!.Value.GetProperty("params");
        Assert.Equal("needs-input", p.GetProperty("state").GetString());
        Assert.Equal("Which region?", p.GetProperty("evidence").GetString());
        var records = p.GetProperty("programStatus");
        Assert.Equal(2, records.GetArrayLength());
        Assert.Equal("deploy", records[1].GetProperty("app").GetString());

        var events = rig.Bus.Recent(EventFilter.Everything).Where(e => e.Type == ActivityPublisher.ProgramStatusEventType).ToList();
        Assert.Equal(2, events.Count);
        var question = events.Single(e => JsonSerializer.Serialize(e.Data).Contains("eu-west"));
        Assert.Equal("p1", question.Subject.ProcessId);
        foreach (var e in events)
        {
            var errors = BeagleTerm.Tests.Events.EventSchemaTests.ErrorsOf(BeagleTerm.Tests.Events.EventSchemaTests.OnTheWire(e));
            Assert.True(errors.Count == 0, string.Join("; ", errors));
        }

        // Cleared: one "clear" event for the record that went, and nothing for the one that did not change.
        await FeedAndSettle(rig, Osc("7501;state=clear:id=eu-west"));
        rig.Pub.Poll(DateTime.UtcNow);
        var after = rig.Bus.Recent(EventFilter.Everything).Where(e => e.Type == ActivityPublisher.ProgramStatusEventType).ToList();
        Assert.Equal(3, after.Count);
        Assert.Contains("\"clear\"", JsonSerializer.Serialize(after[^1].Data));
        Assert.True(BeagleTerm.Tests.Events.EventSchemaTests.ErrorsOf(BeagleTerm.Tests.Events.EventSchemaTests.OnTheWire(after[^1])).Count == 0);
    }

    [Fact]
    public async Task AFloodOfQueries_IsAnsweredBoundedly_NeverStallsTheReadLoop()
    {
        var rig = Make();
        await FeedAndSettle(rig, string.Concat(Enumerable.Repeat(Osc("7501;?"), 200)));
        // Every reply is the reply, whole; how many depends on how fast they drained, never more than were asked.
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && rig.Pty.Written.Text.Length == 0;) await Task.Delay(5);
        var text = rig.Pty.Written.Text;
        Assert.NotEmpty(text);
        Assert.Equal("", text.Replace(P.QueryReply, ""));
    }

    // ---- Stale-state guards: an agent's own records must not outlive the work they describe ----

    private static ActivityClassifier.ReportedTask BgTask(string id, string type, string status) => new(type, status, null, null, id);

    /// <summary>
    /// Claude Code opens a child record per background shell and subagent and never closes one; its Stop hook's
    /// background_tasks says which still run. A record for a task that ended goes; the running one stays.
    /// </summary>
    [Fact]
    public async Task AStopHookReport_ClosesTheRecordsOfBackgroundTasksThatEnded()
    {
        var rig = Make("claude", "p-bg-" + Guid.NewGuid().ToString("N")[..8]);
        await FeedAndSettle(rig, Osc("7501;state=working:app=claude-code")
            + Osc("7501;state=working:id=b3t9d8cfa:title=" + M("until grep -q END out; do sleep 10; done"))
            + Osc("7501;state=working:id=bflgwv57d:title=" + M("tail -f log"))
            + Osc("7501;state=working:id=a557607dee0ec8b57:title=" + M("Agent status hygiene")));

        var tasks = new[] { BgTask("a557607dee0ec8b57", "subagent", "running"), BgTask("bflgwv57d", "shell", "completed") };
        rig.Proc.ReportBackground(ActivityClassifier.FromReportedTasks(tasks), tasks, ClaudeHookScope.Agent);

        // bflgwv57d said ended; b3t9d8cfa is not listed and the report speaks the records' ids (a557… is one).
        Assert.Equal([null, "a557607dee0ec8b57"], Ids(rig));
    }

    [Fact]
    public async Task AReportThatNothingRuns_ClosesEveryChildRecordOfTheAgent_ButNotAScriptsRecords()
    {
        var rig = Make("claude", "p-bg-" + Guid.NewGuid().ToString("N")[..8]);
        await FeedAndSettle(rig, Osc("7501;state=working:app=claude-code")
            + Osc("7501;state=working:id=bhuxy13jg")
            + Osc("7501;state=working:id=build:app=cargo")
            + Osc("7501;state=done:id=bo91quws0"));

        rig.Proc.ReportBackground(null, [], ClaudeHookScope.Agent);

        // The script's own record (app cargo) is not the agent's to close; a done record is a result, kept.
        Assert.Equal([null, "bo91quws0", "build"], Ids(rig));
    }

    /// <summary>
    /// The turn is over (Stop) and a subagent still runs: Claude Code keeps saying working over OSC 7501, which read as
    /// a busy terminal with a spinner while the user's reply sat unsent. It is "working · background" now.
    /// </summary>
    [Fact]
    public async Task AfterTheStopHook_TheAgentsOwnWorking_IsBackgroundWork_UntilANewTurn()
    {
        var rig = Make("claude", "p-bg-" + Guid.NewGuid().ToString("N")[..8]);
        rig.Proc.ReportLifecycle(ActivityClassifier.Idle, ManagedProcess.StopHookSource, null, DateTime.UtcNow.AddSeconds(-30));
        var tasks = new[] { BgTask("ab53b695c688b0844", "subagent", "running") };
        rig.Proc.ReportBackground(ActivityClassifier.FromReportedTasks(tasks), tasks, ClaudeHookScope.Agent);
        await FeedAndSettle(rig, Osc("7501;state=working:app=claude-code")
            + Osc("7501;state=working:id=ab53b695c688b0844:title=" + M("Fix the dispatcher")));

        var resting = rig.Proc.CurrentActivity(DateTime.UtcNow)!;
        Assert.Equal((ActivityClassifier.Working, true), (resting.State, resting.InBackground));
        Assert.Equal("waiting on 1 subagent", resting.Evidence);

        // A prompt submitted is a new turn: working, and not "in the background".
        rig.Proc.ReportLifecycle(ActivityClassifier.Working, "hook:UserPromptSubmit", null, DateTime.UtcNow.AddSeconds(1));
        var busy = rig.Proc.CurrentActivity(DateTime.UtcNow.AddSeconds(1))!;
        Assert.Equal((ActivityClassifier.Working, false), (busy.State, busy.InBackground));
    }

    [Fact]
    public async Task AStopWithNothingBehindIt_LeavesTheProgramsOwnWorkingAlone()
    {
        var rig = Make("claude", "p-bg-" + Guid.NewGuid().ToString("N")[..8]);
        rig.Proc.ReportLifecycle(ActivityClassifier.Idle, ManagedProcess.StopHookSource, null, DateTime.UtcNow.AddSeconds(-30));
        rig.Proc.ReportBackground(null, [], ClaudeHookScope.Agent);
        await FeedAndSettle(rig, Osc("7501;state=working:app=claude-code"));

        var v = rig.Proc.CurrentActivity(DateTime.UtcNow)!;
        Assert.Equal((ActivityClassifier.Working, false), (v.State, v.InBackground));
    }

    [Fact]
    public async Task AWorkingRecordNobodyHasRenewedInHalfADay_Expires_ABlockedOneNever()
    {
        var rig = Make("bash", "p-age-" + Guid.NewGuid().ToString("N")[..8]);
        await FeedAndSettle(rig, Osc("7501;state=working:id=shell1") + Osc("7501;state=blocked:id=ask:kind=question"));
        var later = DateTime.UtcNow + ProgramStatusSet.StaleWorkingAge + TimeSpan.FromMinutes(1);
        rig.Proc.CurrentActivity(later);
        Assert.Equal(["ask"], Ids(rig));
    }

    /// <summary>A claude quit inside a shell with no prompt marks: what it said it was doing went with it.</summary>
    [Fact]
    public async Task WhenTheAgentUnderTheShellIsGone_ItsTransientRecordsAreDropped()
    {
        var rig = Make("bash", "p-gone-" + Guid.NewGuid().ToString("N")[..8]);
        rig.Proc.ProcessTable = () => [new(1, 0, "bash", []), new(2, 1, "claude", [])];
        rig.Proc.RunsAnotherAgentThan("none", DateTime.UtcNow);
        Assert.Equal("claude", rig.Proc.DetectedAgent);
        await FeedAndSettle(rig, Osc("7501;state=working:app=claude-code") + Osc("7501;state=working:id=b1") + Osc("7501;state=done:id=d1"));

        rig.Proc.ProcessTable = () => [new(1, 0, "bash", [])];
        rig.Proc.RunsAnotherAgentThan("none", DateTime.UtcNow);

        Assert.Null(rig.Proc.DetectedAgent);
        Assert.Equal(["d1"], Ids(rig));
    }

    /// <summary>
    /// Found by the program-status model (tests/Statewalk/models/program-status.kdl): a claude that quit with a
    /// subagent still running took its records with it, but not its Stop hook's account of that subagent — the shell
    /// it left read "working · background" for as long as the terminal lived.
    /// </summary>
    [Fact]
    public async Task WhenTheAgentUnderTheShellIsGone_ItsBackgroundWorkIsNoLongerHeld()
    {
        var rig = Make("bash", "p-gone-bg-" + Guid.NewGuid().ToString("N")[..8]);
        rig.Proc.ProcessTable = () => [new(1, 0, "bash", []), new(2, 1, "claude", [])];
        rig.Proc.RunsAnotherAgentThan("none", DateTime.UtcNow);
        rig.Proc.ReportLifecycle(ActivityClassifier.Idle, ManagedProcess.StopHookSource, null, DateTime.UtcNow.AddSeconds(-30));
        var tasks = new[] { BgTask("ab53b695c688b0844", "subagent", "running") };
        rig.Proc.ReportBackground(ActivityClassifier.FromReportedTasks(tasks), tasks, ClaudeHookScope.Agent);
        await FeedAndSettle(rig, Osc("7501;state=working:id=ab53b695c688b0844:app=claude-code"));
        Assert.True(rig.Proc.CurrentActivity(DateTime.UtcNow)!.InBackground);

        rig.Proc.ProcessTable = () => [new(1, 0, "bash", [])];
        rig.Proc.RunsAnotherAgentThan("none", DateTime.UtcNow);

        Assert.Null(rig.Proc.DetectedAgent);
        Assert.Empty(Ids(rig));
        var after = rig.Proc.CurrentActivity(DateTime.UtcNow.Add(ActivityClassifier.BackgroundEndGrace).AddSeconds(1))!;
        Assert.False(after.InBackground);
    }

    private static List<JsonElement> Sent(MemoryStream sink, string method) =>
        Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == method).ToList();
}
