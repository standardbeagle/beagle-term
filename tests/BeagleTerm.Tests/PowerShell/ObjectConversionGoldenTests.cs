using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// One runspace for the class: the objects under test are produced by real PowerShell (so they
/// carry the ETS members — Mode, BaseName, VersionInfo — that a pipeline object has), and a
/// ScriptProperty can only be evaluated on a thread whose default runspace is set.
/// </summary>
public sealed class ObjectConversionRunspace : IDisposable
{
    public Runspace Runspace { get; }

    private readonly TestTempDir _dir = TestTempDir.Create("objconv");
    public string Dir => _dir.Path;

    public ObjectConversionRunspace()
    {
        Directory.CreateDirectory(Path.Combine(Dir, "sub"));
        File.WriteAllText(Path.Combine(Dir, "notes.txt"), "hello");
        File.WriteAllText(Path.Combine(Dir, "app.sqlite"), "not really");
        Runspace = RunspaceFactory.CreateRunspace(InitialSessionState.CreateDefault2());
        Runspace.Open();
    }

    public PSObject[] Invoke(string script)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = Runspace;
        ps.AddScript(script);
        return ps.Invoke().ToArray();
    }

    public T OnRunspaceThread<T>(Func<T> f)
    {
        var previous = Runspace.DefaultRunspace;
        Runspace.DefaultRunspace = Runspace;
        try { return f(); }
        finally { Runspace.DefaultRunspace = previous; }
    }

    public void Dispose()
    {
        Runspace.Dispose();
        _dir.Dispose();
    }
}

/// <summary>
/// The <c>sm.object</c> conversion is a wire contract: the frontend's ObjectTable, its row actions
/// and the transcript replay all read these fields. Allocation work on it must not change one byte
/// of what is sent, so every case here is serialized exactly as the daemon sends it
/// (<see cref="JsonRpcProtocol.SerializeNotification"/>) and compared with the frozen pre-change
/// code (<see cref="LegacyObjectConversion"/>) — and, where the output does not depend on the
/// machine, with a literal captured from that code before the change.
/// </summary>
public sealed class ObjectConversionGoldenTests : IClassFixture<ObjectConversionRunspace>
{
    private readonly ObjectConversionRunspace _rs;

    public ObjectConversionGoldenTests(ObjectConversionRunspace rs) => _rs = rs;

    private static string Wire(ObjectData? obj) =>
        JsonRpcProtocol.SerializeNotification("sm.object", new
        {
            sessionId = "s",
            executionId = "x",
            // The id is a fresh GUID per object by design; everything else must match.
            data = obj is null ? null : obj with { Id = "ID" }
        });

    private (string Legacy, string Current) Both(PSObject o) => _rs.OnRunspaceThread(() =>
        (Wire(LegacyObjectConversion.Convert(o)), Wire(PowerShellExecutionEngine.ConvertToObjectData(o, []))));

    private PSObject One(string script) => Assert.Single(_rs.Invoke(script));

    private string Q(string name) => "'" + Path.Combine(_rs.Dir, name).Replace("'", "''") + "'";

    [Fact]
    public void FileInfo_MatchesThePreChangeConversion()
    {
        var (legacy, current) = Both(One($"[System.IO.FileInfo]::new({Q("notes.txt")})"));
        Assert.Equal(legacy, current);
        Assert.Contains("\"kind\":\"fileInfo\"", current, StringComparison.Ordinal);
    }

    /// <summary>
    /// A listing's row is the pre-change row without the members no listing shows, in the same order with the same values,
    /// and says it is partial. The whole conversion, which the info panel asks for, is the pre-change row.
    /// </summary>
    [Theory]
    [InlineData("notes.txt")]
    [InlineData("app.sqlite")]
    [InlineData("sub")]
    public void ListingRow_IsThePreChangeRowWithoutTheSkippedMembers(string name)
    {
        var (legacy, listing, whole) = _rs.OnRunspaceThread(() =>
        {
            var o = One($"Get-Item -LiteralPath {Q(name)}");
            return (LegacyObjectConversion.Convert(o)!, PowerShellExecutionEngine.ConvertToObjectData(o, [], listingRow: true)!,
                PowerShellExecutionEngine.ConvertToObjectData(o, [])!);
        });
        var kept = legacy.Properties.Where(p => !ListingRows.DroppedMembers.Contains(p.Key)).ToDictionary();
        Assert.True(kept.Count < legacy.Properties.Count);
        Assert.Equal(Wire(legacy with { Properties = kept, Partial = true }), Wire(listing));
        Assert.Equal(Wire(legacy), Wire(whole));
        Assert.DoesNotContain("partial", Wire(whole), StringComparison.Ordinal);
    }

    /// <summary>
    /// <see cref="UnlinkedFile"/> answers Mode, LinkType and LinkTarget for a file that is no link. Each kind of file it must
    /// tell apart gets what PowerShell itself says.
    /// </summary>
    [Fact]
    public void LinksAndOddFiles_MatchThePreChangeConversion()
    {
        var windows = OperatingSystem.IsWindows();
        var made = _rs.Invoke(
            $"$d = Join-Path {Q("sub")} 'links'; $null = New-Item -ItemType Directory $d -Force; " +
            "Set-Content \"$d/plain.txt\" x; Set-Content \"$d/twice.txt\" x; Set-Content \"$d/gone.txt\" x; " +
            "$null = New-Item -ItemType HardLink -Path \"$d/hard.txt\" -Target \"$d/twice.txt\" -Force; " +
            "Set-Content \"$d/readonly.txt\" x; (Get-Item \"$d/readonly.txt\").IsReadOnly = $true; " +
            "$null = New-Item -ItemType Directory \"$d/dir\" -Force; " +
            (windows
                ? "$null = New-Item -ItemType Junction -Path \"$d/junction\" -Target \"$d/dir\" -Force; " +
                  "(Get-Item \"$d/plain.txt\").Attributes = 'Hidden, System'; "
                : "$null = New-Item -ItemType SymbolicLink -Path \"$d/soft.txt\" -Target \"$d/plain.txt\" -Force; ") +
            "$all = Get-ChildItem $d -Force; Remove-Item \"$d/gone.txt\"; $all");
        try
        {
            Assert.Equal(7, made.Length);
            foreach (var o in made)
            {
                var (legacy, current) = Both(o);
                Assert.Equal(legacy, current);
            }
            var hard = _rs.OnRunspaceThread(() => PowerShellExecutionEngine.ConvertToObjectData(made.Single(o => o.ToString().EndsWith("hard.txt", StringComparison.Ordinal)), [], listingRow: true))!;
            Assert.Equal("HardLink", hard.Properties["LinkType"]);
        }
        finally { _rs.Invoke($"Get-ChildItem {Q("sub")} -Recurse -Force -File | ForEach-Object {{ $_.Attributes = 'Normal' }}"); }
    }

    /// <summary>A Mode the user's own type data gives is theirs, also for a file that is no link.</summary>
    [Fact]
    public void AReplacedMode_IsRead()
    {
        _rs.Invoke("Update-TypeData -TypeName System.IO.FileInfo -MemberType ScriptProperty -MemberName Mode -Value { 'mine' } -Force");
        try
        {
            var row = _rs.OnRunspaceThread(() => PowerShellExecutionEngine.ConvertToObjectData(One($"Get-Item -LiteralPath {Q("notes.txt")}"), [], listingRow: true))!;
            Assert.Equal("mine", row.Properties["Mode"]);
        }
        finally { _rs.Invoke("Remove-TypeData -TypeName System.IO.FileInfo; Update-TypeData"); }
    }

    /// <summary>The SQLite row gets the extra Database action — the one branch FileActionsFor has.</summary>
    [Fact]
    public void FileInfo_ForADatabaseFile_MatchesThePreChangeConversion()
    {
        var (legacy, current) = Both(One($"[System.IO.FileInfo]::new({Q("app.sqlite")})"));
        Assert.Equal(legacy, current);
        Assert.Contains("\"actionType\":\"database\"", current, StringComparison.Ordinal);
    }

    /// <summary>
    /// An instance NoteProperty on an otherwise-typed object: anything cached per TYPE must not
    /// lose (or leak to the next object) a member only this INSTANCE has.
    /// </summary>
    [Fact]
    public void FileInfo_WithAnInstanceNoteProperty_KeepsIt_AndTheNextFileDoesNotInheritIt()
    {
        var (legacy, current) = Both(One(
            $"$f = [System.IO.FileInfo]::new({Q("notes.txt")}); " +
            "$f.PSObject.Properties.Add([psnoteproperty]::new('Extra', 7)); $f"));
        Assert.Equal(legacy, current);
        Assert.Contains("\"Extra\":7", current, StringComparison.Ordinal);

        var (legacyPlain, currentPlain) = Both(One($"[System.IO.FileInfo]::new({Q("notes.txt")})"));
        Assert.Equal(legacyPlain, currentPlain);
        Assert.DoesNotContain("Extra", currentPlain, StringComparison.Ordinal);
    }

    [Fact]
    public void DirectoryInfo_MatchesThePreChangeConversion()
    {
        var (legacy, current) = Both(One($"[System.IO.DirectoryInfo]::new({Q("sub")})"));
        Assert.Equal(legacy, current);
        Assert.Contains("\"kind\":\"directoryInfo\"", current, StringComparison.Ordinal);
    }

    /// <summary>
    /// A live process's counters move between two reads, so a byte comparison cannot work. Read
    /// it old, new, old: every field the two OLD reads agree on must be the new read's too, and
    /// every field the new read has must be one the old reads have — same keys, same order.
    /// </summary>
    [Fact]
    public void Process_MatchesThePreChangeConversion_OnEveryStableField()
    {
        var p = One("[System.Diagnostics.Process]::GetCurrentProcess()");
        var (a, current) = Both(p);
        var (b, _) = Both(p);

        var oldA = JsonNode.Parse(a)!["params"]!["data"]!.AsObject();
        var oldB = JsonNode.Parse(b)!["params"]!["data"]!.AsObject();
        var now = JsonNode.Parse(current)!["params"]!["data"]!.AsObject();

        Assert.Equal(oldA.Select(kv => kv.Key), now.Select(kv => kv.Key));
        foreach (var (key, value) in oldA)
        {
            if (key is "properties" or "columnValues") continue;
            Assert.True(JsonNode.DeepEquals(value, now[key]), $"{key}: {value?.ToJsonString()} vs {now[key]?.ToJsonString()}");
        }

        var propsA = oldA["properties"]!.AsObject();
        var propsB = oldB["properties"]!.AsObject();
        var propsNow = now["properties"]!.AsObject();
        Assert.Equal(propsA.Select(kv => kv.Key), propsNow.Select(kv => kv.Key));
        var stable = 0;
        foreach (var (key, value) in propsA)
        {
            if (!JsonNode.DeepEquals(value, propsB[key])) continue; // a counter that moved
            stable++;
            Assert.True(JsonNode.DeepEquals(value, propsNow[key]), $"{key}: {value?.ToJsonString()} vs {propsNow[key]?.ToJsonString()}");
        }
        Assert.True(stable > 20, $"only {stable} stable process properties compared");

        var colsA = oldA["columnValues"]!.AsArray();
        var colsNow = now["columnValues"]!.AsArray();
        Assert.Equal(colsA.Count, colsNow.Count);
        Assert.Equal(colsA[0]!.GetValue<string>(), colsNow[0]!.GetValue<string>()); // Id
        Assert.Equal(colsA[2]!.GetValue<string>(), colsNow[2]!.GetValue<string>()); // ProcessName
    }

    private const string PsCustomObjectScript =
        "[pscustomobject]@{ Name = 'alpha'; Count = 3; Ratio = 0.5; Flag = $true; " +
        "When = [datetime]::new(2024, 1, 2, 3, 4, 5, [DateTimeKind]::Utc); " +
        "Nested = [pscustomobject]@{ inner = 'deep' }; List = @(1, 'two', 3); Missing = $null; " +
        "Many = 1..12; Span = [timespan]::FromSeconds(90) }";

    // Captured from the pre-change conversion (LegacyObjectConversion), before any change was made; the columns came
    // later, with the grid for objects a script made.
    private const string PsCustomObjectGolden =
        """{"jsonrpc":"2.0","method":"sm.object","params":{"sessionId":"s","executionId":"x","data":{"id":"ID","typeName":"System.Management.Automation.PSCustomObject","displayName":"@{Name=alpha; Count=3; Ratio=0.5; Flag=True; When=2024-01-02T03:04:05.0000000Z; Nested=@{inner=deep}; List=1, two, 3; Missing=; Many=1, 2, 3, 4, 5, 6, 7, 8, 9, 10; Span=00:01:30}","kind":"generic","properties":{"Name":"alpha","Count":3,"Ratio":0.5,"Flag":true,"When":"2024-01-02T03:04:05.0000000Z","Nested":"@{inner=deep}","List":[1,"two",3],"Missing":null,"Many":[1,2,3,4,5,6,7,8,9,10],"Span":"00:01:30"},"isExpandable":false,"columns":[{"name":"Name","label":"Name","align":"left"},{"name":"Count","label":"Count","align":"right"},{"name":"Ratio","label":"Ratio","align":"right"},{"name":"Flag","label":"Flag","align":"left"},{"name":"When","label":"When","align":"left"},{"name":"Nested","label":"Nested","align":"left"},{"name":"List","label":"List","align":"left"},{"name":"Missing","label":"Missing","align":"left"},{"name":"Many","label":"Many","align":"left"},{"name":"Span","label":"Span","align":"left"}],"columnValues":["alpha","3","0.5","True","2024-01-02T03:04:05.0000000Z","@{inner=deep}","1, two, 3","","1, 2, 3, 4, 5, 6, 7, 8, 9, 10","00:01:30"],"actions":[]}}}""";

    [Fact]
    public void PsCustomObject_WithNoteProperties_MatchesThePreChangeConversion_AndTheGolden()
    {
        var (legacy, current) = Both(One(PsCustomObjectScript));
        Assert.Equal(legacy, current);
        Assert.Equal(PsCustomObjectGolden, current);
    }

    [Fact]
    public void ALargeScriptObject_HasBoundedColumnsAndCells_AndKeepsEveryPropertyInFull()
    {
        var o = One("$h = [ordered]@{ Text = 'x' * 2000 }; 1..40 | ForEach-Object { $h[\"C$_\"] = $_ }; [pscustomobject]$h");
        var data = _rs.OnRunspaceThread(() => PowerShellExecutionEngine.ConvertToObjectData(o, []))!;
        Assert.Equal(16, data.Columns.Count);
        Assert.Equal(16, data.ColumnValues.Count);
        Assert.Equal(501, data.ColumnValues[0].Length);
        Assert.Equal(41, data.Properties.Count);
        Assert.Equal(2000, ((string)data.Properties["Text"]!).Length);
    }

    /// <summary>The summary-rebuild branch: a nested object PSObject.ToString() renders as `@{outer=}`.</summary>
    private const string NestedOnlyGolden =
        """{"jsonrpc":"2.0","method":"sm.object","params":{"sessionId":"s","executionId":"x","data":{"id":"ID","typeName":"System.Management.Automation.PSCustomObject","displayName":"@{outer=@{inner=deep-value}; gone=}","kind":"generic","properties":{"outer":"@{inner=deep-value}","gone":null},"isExpandable":false,"columns":[{"name":"outer","label":"outer","align":"left"},{"name":"gone","label":"gone","align":"left"}],"columnValues":["@{inner=deep-value}",""],"actions":[]}}}""";

    [Fact]
    public void PsCustomObject_WithAnEmptyValueSlot_RebuildsTheSummaryAsBefore()
    {
        var (legacy, current) = Both(One("[pscustomobject]@{ outer = [pscustomobject]@{ inner = 'deep-value' }; gone = $null }"));
        Assert.Equal(legacy, current);
        Assert.Equal(NestedOnlyGolden, current);
    }

    /// <summary>One key: a hashtable's key order is hash order, which is randomized per process.</summary>
    private const string HashtableGolden =
        """{"jsonrpc":"2.0","method":"sm.object","params":{"sessionId":"s","executionId":"x","data":{"id":"ID","typeName":"System.Collections.Hashtable","displayName":"Hashtable","kind":"generic","properties":{"IsReadOnly":false,"IsFixedSize":false,"IsSynchronized":false,"Keys":["only"],"Values":["one"],"SyncRoot":["[only, one]"],"Count":1},"isExpandable":false,"columns":[],"columnValues":[],"actions":[]}}}""";

    [Fact]
    public void Hashtable_MatchesThePreChangeConversion_AndTheGolden()
    {
        var (legacy, current) = Both(One("@{ only = 'one' }"));
        Assert.Equal(legacy, current);
        Assert.Equal(HashtableGolden, current);
    }

    [Theory]
    [InlineData("42")]
    [InlineData("'text'")]
    [InlineData("[datetime]::new(2024, 1, 2)")]
    [InlineData("[pscustomobject]@{}")]
    public void ScalarsAndEmptyObjects_AreNotObjects_AsBefore(string script)
    {
        var o = One(script);
        Assert.Null(_rs.OnRunspaceThread(() => LegacyObjectConversion.Convert(o)));
        Assert.Null(_rs.OnRunspaceThread(() => PowerShellExecutionEngine.ConvertToObjectData(o, [])));
    }

    /// <summary>
    /// The converters' shared property extraction (<c>BuildObjectData</c> → ExtractProperties),
    /// which every BeagleXxx / PsBash row — bash-mode <c>ls</c> included — goes through.
    /// </summary>
    [Fact]
    public void ExtractProperties_MatchesThePreChangeExtraction()
    {
        foreach (var o in new[]
                 {
                     One(PsCustomObjectScript),
                     One($"[System.IO.FileInfo]::new({Q("notes.txt")})"),
                     One("@{ only = 'one' }"),
                 })
        {
            var legacy = _rs.OnRunspaceThread(() => JsonSerializer.Serialize(LegacyObjectConversion.ExtractProperties(o)));
            var current = _rs.OnRunspaceThread(() => JsonSerializer.Serialize(ObjectTypeConverterHelpers.ExtractProperties(o)));
            Assert.Equal(legacy, current);
        }
    }

    /// <summary>
    /// Bash-mode <c>ls</c> rows (PsBash.LsEntry) — the 5,000-file listing case — through the real
    /// converter: a file, a SQLite file (extra Database action), a directory, and a row with no
    /// path (no actions at all).
    /// </summary>
    [Theory]
    [InlineData("notes.txt", "$false", "C:\\work\\notes.txt", "5")]
    [InlineData("app.db", "$false", "C:\\work\\app.db", "123456")]
    [InlineData("src", "$true", "C:\\work\\src", "4096")]
    [InlineData("orphan", "$false", "", "0")]
    public void PsBashLsEntry_MatchesThePreChangeConversion(string name, string isDir, string fullPath, string size)
    {
        var o = One(
            "[pscustomobject]@{ PSTypeName = 'PsBash.LsEntry'; " +
            $"Name = '{name}'; IsDirectory = {isDir}; FullPath = '{fullPath}'; Permissions = '-rw-r--r--'; " +
            $"Owner = 'me'; Group = 'staff'; SizeBytes = {size}; LastModified = 'Nov 14 02:00'; BashText = '{name}' }}");
        var converter = new BeagleTerm.PowerShell.Converters.PsBashObjectConverter();
        var legacy = _rs.OnRunspaceThread(() => Wire(LegacyObjectConversion.ConvertPsBashLsEntry(o)));
        var current = _rs.OnRunspaceThread(() => Wire(converter.TryConvert(o)));
        Assert.Equal(legacy, current);
        Assert.Contains("\"kind\":\"fileEntry\"", current, StringComparison.Ordinal);
    }

    /// <summary>
    /// What one row costs to convert, measured on this thread only (so parallel tests do not
    /// count): the current conversion must allocate less than the frozen pre-change one, for the
    /// <c>Get-ChildItem</c> row and the bash-mode <c>ls</c> row alike. The numbers are written to
    /// <c>BEAGLE_ALLOC_REPORT</c> when it names a file — a green run keeps no TRX to read them from.
    /// </summary>
    [Fact]
    public void Conversion_AllocatesLessPerRowThanThePreChangeCode()
    {
        var file = One($"[System.IO.FileInfo]::new({Q("notes.txt")})");
        var ls = One(
            "[pscustomobject]@{ PSTypeName = 'PsBash.LsEntry'; Name = 'notes.txt'; IsDirectory = $false; " +
            "FullPath = 'C:\\work\\notes.txt'; Permissions = '-rw-r--r--'; Owner = 'me'; Group = 'staff'; " +
            "SizeBytes = 5; LastModified = 'Nov 14 02:00'; BashText = 'notes.txt' }");
        var converter = new BeagleTerm.PowerShell.Converters.PsBashObjectConverter();

        var fileLegacy = PerRow(() => LegacyObjectConversion.Convert(file));
        var fileCurrent = PerRow(() => PowerShellExecutionEngine.ConvertToObjectData(file, []));
        var lsLegacy = PerRow(() => LegacyObjectConversion.ConvertPsBashLsEntry(ls));
        var lsCurrent = PerRow(() => converter.TryConvert(ls));

        if (Environment.GetEnvironmentVariable("BEAGLE_ALLOC_REPORT") is { Length: > 0 } report)
            File.AppendAllText(report,
                $"FileInfo bytes/row legacy={fileLegacy} current={fileCurrent}; " +
                $"PsBash.LsEntry bytes/row legacy={lsLegacy} current={lsCurrent}{Environment.NewLine}");

        Assert.True(fileCurrent < fileLegacy, $"FileInfo: {fileCurrent} >= {fileLegacy} bytes/row");
        Assert.True(lsCurrent < lsLegacy, $"PsBash.LsEntry: {lsCurrent} >= {lsLegacy} bytes/row");
    }

    private long PerRow(Func<ObjectData?> convert) => _rs.OnRunspaceThread(() =>
    {
        const int rows = 200;
        for (var i = 0; i < 20; i++) GC.KeepAlive(convert()); // JIT, ETS type tables, thread-static buffer
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < rows; i++) GC.KeepAlive(convert());
        return (GC.GetAllocatedBytesForCurrentThread() - before) / rows;
    });
}
