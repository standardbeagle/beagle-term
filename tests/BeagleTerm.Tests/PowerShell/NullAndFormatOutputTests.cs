using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using Xunit;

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
/// </summary>
[Collection("PsRunspaceSerial")]
public class NullAndFormatOutputTests : IDisposable
{
    private readonly PowerShellHost _host = new("NullFormatOutputTests");

    public void Dispose() => _host.Dispose();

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
