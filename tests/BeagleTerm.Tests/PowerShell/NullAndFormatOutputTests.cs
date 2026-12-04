using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Output-conversion regressions found by driving the real terminal (2026-07-27).
///
/// Three separate ways the rendering path lost or mangled user output:
///
/// 1. A `$null` pipeline element arrives as a NULL entry in PSDataCollection&lt;PSObject&gt;.
///    Dereferencing it threw a NullReferenceException from inside the DataAdded handler,
///    which tore down output processing for the REST of the pipeline — so `@(1, $null, 3)`
///    rendered `1`, an NRE, and silently dropped the `3`. This was not exotic: every
///    `... | ForEach-Object { $_.SomeNullableProp }` hit it once per null.
///
/// 2. `Format-Table`/`Format-List` emit internal records that an Out-* cmdlet is supposed to
///    consume. Rendered directly they surfaced as bare "FormatEntryData"/"GroupStartData"
///    rows, i.e. two of the most-typed cmdlets in PowerShell produced no usable output.
///
/// 3. A nested PSCustomObject's `BaseObject.ToString()` is the EMPTY STRING (not null), so
///    the `?? ps.ToString()` fallback never fired and the value rendered as `@{outer=}` —
///    invisible, even though `$o.outer.inner` returned it fine.
///
/// One host for the class (<see cref="SharedPowerShellHostFixture"/>): every test asserts only on
/// the output of commands it ran itself, and none sets a variable, location or module another
/// reads. The cancellation tests stay on it on purpose — a cancelled command is awaited until its
/// pipeline has stopped, and the format renderer carrying nothing over to the next command is
/// itself a claim here (<see cref="FormatTable_CancelledMidTable_KeepsItsRowsAndTheNextTableStillRenders"/>).
/// </summary>
[Collection("PsRunspaceSerial")]
public class NullAndFormatOutputTests : IClassFixture<SharedPowerShellHostFixture>
{
    private readonly PowerShellHost _host;

    public NullAndFormatOutputTests(SharedPowerShellHostFixture fixture) => _host = fixture.Host;

    private async Task<(List<OutputBlock> Outputs, List<ObjectData> Objects, List<string> Errors)> Run(string command)
    {
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        await _host.ExecuteAsync(command, outputs.Add, objects.Add, errors.Add);

        return (outputs, objects, errors);
    }

    private static string AllText(List<OutputBlock> outputs) =>
        string.Join("\n", outputs.Select(o => o.Content));

    // ── 1. null pipeline elements ────────────────────────────────────────────────

    [Fact]
    public async Task BareNull_ProducesNoError()
    {
        var (outputs, _, errors) = await Run("$null");

        Assert.Empty(errors);
        Assert.DoesNotContain("Object reference", AllText(outputs));
    }

    [Fact]
    public async Task WriteOutputNull_ProducesNoError()
    {
        var (_, _, errors) = await Run("Write-Output $null");

        Assert.Empty(errors);
    }

    [Fact]
    public async Task NullInArrayLiteral_DoesNotDropOutputAfterIt()
    {
        // The regression: `3` never reached the user because the NRE killed the handler.
        var (outputs, _, errors) = await Run("@(1, $null, 3)");

        var text = AllText(outputs);
        Assert.Empty(errors);
        Assert.Contains("1", text);
        Assert.Contains("3", text);
    }

    [Fact]
    public async Task NullPropertyProjection_ProducesNoErrors()
    {
        // The everyday shape of this bug — a property that is null on ordinary objects.
        var (_, _, errors) = await Run(
            "1..3 | ForEach-Object { [pscustomobject]@{ V = $null } } | ForEach-Object { $_.V }");

        Assert.Empty(errors);
    }

    [Fact]
    public async Task NullsInterleavedWithValues_KeepEveryValue()
    {
        var (outputs, _, errors) = await Run(
            "1,2,3 | ForEach-Object { if ($_ -eq 2) { $null } else { \"v$_\" } }");

        var text = AllText(outputs);
        Assert.Empty(errors);
        Assert.Contains("v1", text);
        Assert.Contains("v3", text);
    }

    // ── 2. Format-* internal records ─────────────────────────────────────────────

    [Fact]
    public async Task FormatTable_DoesNotLeakInternalFormatRecords()
    {
        var (outputs, objects, _) = await Run("'alpha','beta' | Format-Table");

        var text = AllText(outputs);
        Assert.DoesNotContain("FormatEntryData", text);
        Assert.DoesNotContain("FormatStartData", text);
        Assert.DoesNotContain("GroupStartData", text);
        Assert.DoesNotContain(objects, o => o.TypeName.Contains("Internal.Format"));
    }

    [Fact]
    public async Task FormatTable_RendersTheActualValues()
    {
        var (outputs, _, _) = await Run("'alpha','beta' | Format-Table");

        var text = AllText(outputs);
        Assert.Contains("alpha", text);
        Assert.Contains("beta", text);
    }

    [Fact]
    public async Task FormatList_DoesNotLeakInternalFormatRecords()
    {
        var (outputs, objects, _) = await Run(
            "[pscustomobject]@{ Name = 'formatted-name' } | Format-List");

        var text = AllText(outputs);
        Assert.DoesNotContain("FormatEntryData", text);
        Assert.DoesNotContain("FormatEndData", text);
        Assert.DoesNotContain(objects, o => o.TypeName.Contains("Internal.Format"));
        Assert.Contains("formatted-name", text);
    }

    /// <summary>
    /// Runs <paramref name="command"/>, which must block on <c>$gate</c> after emitting the rows
    /// under test, and returns once <paramref name="marker"/> has been rendered — with the
    /// command still running. The caller asserts on what is on screen, then the gate is opened.
    /// </summary>
    private async Task<(List<OutputBlock> Early, List<OutputBlock> All)> RunUntilRendered(
        Func<string, string> command, string marker)
    {
        var gate = Path.Combine(Path.GetTempPath(), $"beagle-fmt-gate-{Guid.NewGuid():N}");
        var waitForGate = $"while (-not (Test-Path -LiteralPath '{gate}')) {{ Start-Sleep -Milliseconds 20 }}";
        var outputs = new List<OutputBlock>();
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? run = null;

        try
        {
            run = _host.ExecuteAsync(command(waitForGate),
                o =>
                {
                    lock (outputs) outputs.Add(o);
                    if (o.Content.Contains(marker)) rendered.TrySetResult();
                },
                _ => { }, _ => { });

            await rendered.Task.WaitAsync(TestTimeouts.Hang);

            // The source is still blocked on the gate: the row arrived mid-pipeline.
            Assert.False(run.IsCompleted);
            List<OutputBlock> early;
            lock (outputs) early = [.. outputs];

            File.WriteAllText(gate, "");
            await run.WaitAsync(TestTimeouts.Hang);
            return (early, outputs);
        }
        finally
        {
            // The host is shared by the class: a failed assertion above must not leave its
            // runspace spinning on the gate under every test that follows.
            if (run is { IsCompleted: false })
            {
                File.WriteAllText(gate, "");
                try { await run.WaitAsync(TimeSpan.FromSeconds(30)); } catch { }
            }
            File.Delete(gate);
        }
    }

    /// <summary>
    /// Format records used to be buffered until the pipeline ended, so <c>... | Format-List</c>
    /// over a slow source showed nothing until it finished. A list entry needs no widths, so the
    /// very first one is on screen while the command that produced it is still running.
    /// </summary>
    [Fact]
    public async Task FormatList_FirstEntryAppearsBeforeThePipelineCompletes()
    {
        var (early, all) = await RunUntilRendered(wait =>
            "& { [pscustomobject]@{ Name = 'first-row' }; " + wait + "; " +
            "[pscustomobject]@{ Name = 'second-row' } } | Format-List",
            marker: "first-row");

        Assert.DoesNotContain("second-row", AllText(early));

        var text = AllText(all);
        Assert.True(text.IndexOf("first-row", StringComparison.Ordinal) <
                    text.IndexOf("second-row", StringComparison.Ordinal));
        Assert.DoesNotContain("FormatEntryData", text);
    }

    /// <summary>
    /// A table whose columns have no declared widths is sized by Out-String from the rows of its
    /// first 300 ms, and Out-String only looks at the clock when a record ARRIVES — so those rows
    /// come out with the first record that arrives after the window (the same in a pwsh console:
    /// a lone first row waits for the second). From then on each row is rendered as it is
    /// produced. This pins that: the rows are on screen, under one header, sized to the widest of
    /// them, while the source is still running.
    /// </summary>
    [Fact]
    public async Task FormatTable_RowsAppearBeforeThePipelineCompletes()
    {
        var (early, all) = await RunUntilRendered(wait =>
            "& { [pscustomobject]@{ Name = 'first-row' }; Start-Sleep -Milliseconds 700; " +
            "[pscustomobject]@{ Name = 'second-row-is-wider' }; " + wait + "; " +
            "[pscustomobject]@{ Name = 'third-row' } } | Format-Table",
            marker: "second-row-is-wider");

        var earlyText = AllText(early);
        Assert.Contains("first-row", earlyText);
        Assert.DoesNotContain("third-row", earlyText);
        // Header, rule and rows as a console shows them: the rule spans the widest sized row.
        Assert.Contains(early, o => o.Content.Trim() == "Name");
        Assert.Contains(early, o => o.Content.Trim() == new string('-', 4));
        Assert.Contains(early, o => o.Content.TrimEnd() == "first-row");
        Assert.Contains(early, o => o.Content.TrimEnd() == "second-row-is-wider");

        var text = AllText(all);
        Assert.True(text.IndexOf("second-row-is-wider", StringComparison.Ordinal) <
                    text.IndexOf("third-row", StringComparison.Ordinal));
        // One table, one header.
        Assert.Single(all, o => o.Content.Trim() == "Name");
        Assert.DoesNotContain("FormatEntryData", text);
    }

    /// <summary>
    /// A table with declared column widths (any type with a table view — processes, files) has
    /// nothing to size, so its first row is rendered the moment it is produced.
    /// </summary>
    [Fact]
    public async Task FormatTable_WithAViewsOwnWidths_FirstRowAppearsImmediately()
    {
        var (early, all) = await RunUntilRendered(wait =>
            "& { Get-Process -Id $PID; " + wait + "; Get-Process -Id $PID } | Format-Table",
            marker: Environment.ProcessId.ToString());

        Assert.Contains(early, o => o.Content.Contains("ProcessName"));
        Assert.Equal(1, early.Count(o => o.Content.Contains(Environment.ProcessId.ToString())));
        Assert.Equal(2, all.Count(o => o.Content.Contains(Environment.ProcessId.ToString())));
    }

    [Fact]
    public async Task FormatOutput_KeepsItsPlaceAmongOtherOutput()
    {
        // The table renders on another thread; what follows it must still land after it.
        var (outputs, _, errors) = await Run(
            "'before-marker'; " +
            "[pscustomobject]@{ Name = 'table-row' } | Format-Table; " +
            "'middle-marker'; " +
            "[pscustomobject]@{ Name = 'list-row' } | Format-List; " +
            "'after-marker'");

        Assert.Empty(errors);
        var text = AllText(outputs);
        var positions = new[] { "before-marker", "table-row", "middle-marker", "list-row", "after-marker" }
            .Select(marker => text.IndexOf(marker, StringComparison.Ordinal))
            .ToArray();

        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.OrderBy(p => p), positions);
    }

    [Fact]
    public async Task FormatTable_CancelledMidTable_KeepsItsRowsAndTheNextTableStillRenders()
    {
        var outputs = new List<OutputBlock>();
        using var cts = new CancellationTokenSource();

        // Cancelled while the sequence is still open: no GroupEnd/FormatEnd ever arrives, and
        // the row is still inside Out-String's sizing window (see the test above) — the warning,
        // written after Format-Table has taken the row, is the signal that it is in there.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.ExecuteAsync(
            "& { [pscustomobject]@{ Name = 'kept-row' }; Write-Warning 'formatted'; Start-Sleep 30 } | Format-Table",
            o =>
            {
                lock (outputs) outputs.Add(o);
                if (o.Stream == OutputStream.Warning) cts.Cancel();
            },
            _ => { }, _ => { }, cts.Token).WaitAsync(TestTimeouts.Hang));

        Assert.Contains("kept-row", AllText(outputs));

        // The abandoned sequence must not leak into the next command's table.
        var (next, _, errors) = await Run("[pscustomobject]@{ Other = 'next-row' } | Format-Table");

        var text = AllText(next);
        Assert.Empty(errors);
        Assert.Contains("Other", text);
        Assert.Contains("next-row", text);
        Assert.DoesNotContain("kept-row", text);
        Assert.DoesNotContain("FormatEntryData", text);
    }

    /// <summary>
    /// The render used to sit on the success path alone — so stopping a command threw away every
    /// row it had already formatted.
    /// </summary>
    [Fact]
    public async Task FormatTable_OutputSurvivesCancellation()
    {
        var outputs = new List<OutputBlock>();
        using var cts = new CancellationTokenSource();

        // The warning is the signal that the table's records are already buffered.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.ExecuteAsync(
            "[pscustomobject]@{ Name = 'kept-row' } | Format-Table; Write-Warning 'formatted'; Start-Sleep 30",
            o =>
            {
                lock (outputs) outputs.Add(o);
                if (o.Stream == OutputStream.Warning) cts.Cancel();
            },
            _ => { }, _ => { }, cts.Token).WaitAsync(TestTimeouts.Hang));

        var text = AllText(outputs);
        Assert.Contains("kept-row", text);
        Assert.DoesNotContain("FormatEntryData", text);
    }

    [Fact]
    public async Task FormatTable_OutputSurvivesATerminatingError()
    {
        var outputs = new List<OutputBlock>();

        // Whether the throw surfaces as an exception or an error record is not this test's point.
        try
        {
            await _host.ExecuteAsync(
                "[pscustomobject]@{ Name = 'kept-row' } | Format-Table; throw 'boom'",
                outputs.Add, _ => { }, _ => { });
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { }

        Assert.Contains("kept-row", AllText(outputs));
    }

    // ── 3. nested objects ────────────────────────────────────────────────────────

    [Fact]
    public async Task NestedPSCustomObject_NestedValueIsVisible()
    {
        var (outputs, objects, _) = await Run(
            "[pscustomobject]@{ outer = [pscustomobject]@{ inner = 'deep-value' } }");

        // Previously rendered as the text `@{outer=}` — the value was nowhere on screen.
        var rendered = AllText(outputs) +
                       string.Join("\n", objects.SelectMany(o => o.Properties.Select(p => $"{p.Key}={p.Value}")));

        Assert.Contains("deep-value", rendered);
    }

    [Fact]
    public async Task NestedPSCustomObject_RowLabelShowsNestedValue()
    {
        // Properties carrying the value isn't enough — the collapsed row renders DisplayName,
        // which came from the same lossy PSObject.ToString() and read `@{outer=}` on screen.
        var (_, objects, _) = await Run(
            "[pscustomobject]@{ outer = [pscustomobject]@{ inner = 'deep-value' } }");

        var obj = Assert.Single(objects);
        Assert.Contains("deep-value", obj.DisplayName);
    }

    [Fact]
    public async Task NullProperty_StillRendersPowerShellsEmptySlot()
    {
        // Guard the fix above from over-reaching: a genuinely null property should keep
        // rendering the way PowerShell renders it, as an empty value.
        var (_, objects, _) = await Run("[pscustomobject]@{ a = $null }");

        var obj = Assert.Single(objects);
        Assert.Contains("a=", obj.DisplayName);
        Assert.Null(obj.Properties["a"]);
    }

    [Fact]
    public async Task SinglePropertyObject_RendersAsObjectNotEmptyText()
    {
        var (_, objects, _) = await Run("[pscustomobject]@{ only = 'single-value' }");

        var obj = Assert.Single(objects);
        Assert.True(obj.Properties.ContainsKey("only"));
        Assert.Equal("single-value", obj.Properties["only"]?.ToString());
    }
}
