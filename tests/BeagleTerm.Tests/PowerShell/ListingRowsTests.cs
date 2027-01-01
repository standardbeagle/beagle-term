using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// The rows a file tree asks for (<see cref="ListingRows"/>): a real Get-ChildItem row loses the members that repeat
/// another or that no listing view reads, keeps every one the listing and its row actions read, and is a fraction of
/// the full row's bytes, which is what let a 5,000-entry folder fit the runspace link at all.
/// </summary>
public sealed class ListingRowsTests(ObjectConversionRunspace rs) : IClassFixture<ObjectConversionRunspace>
{
    /// <summary>
    /// How long the rows' folder path is. Much of what a listing row leaves out is that path again, so the bytes saved
    /// depend on its length; with the machine's own temp folder, a short one (<c>D:\a\_temp</c>) missed the limit by 0.3 %.
    /// </summary>
    private const int FolderPathLength = 100;

    private ObjectData Row(string name)
    {
        var folder = Path.Combine(rs.Dir, new string('d', Math.Max(1, FolderPathLength - rs.Dir.Length - 1)));
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "hello");
        return rs.OnRunspaceThread(() =>
            PowerShellExecutionEngine.ConvertToObjectData(Assert.Single(rs.Invoke($"Get-Item -LiteralPath '{Path.Combine(folder, name)}'")), [])
            ?? throw new InvalidOperationException("no row"));
    }

    private T OnFile<T>(string script, Func<System.Management.Automation.PSObject, T> read) =>
        rs.OnRunspaceThread(() => read(Assert.Single(rs.Invoke($"$f = Get-Item -LiteralPath '{Path.Combine(rs.Dir, "notes.txt")}'; {script}; $f"))));

    /// <summary>The point of the exercise: a member a listing leaves out is never read, not read and then dropped.</summary>
    [Fact]
    public void AMemberLeftOut_IsNotRead()
    {
        // A left-out member as type data that counts its reads.
        rs.Invoke("$global:reads = 0; Update-TypeData -TypeName System.IO.FileInfo -MemberType ScriptProperty -MemberName Root -Value { $global:reads++; 'r' } -Force");
        int Reads() => (int)Assert.Single(rs.Invoke("$global:reads")).BaseObject;
        try
        {
            var listing = OnFile("", f => PowerShellExecutionEngine.ConvertToObjectData(f, [], listingRow: true))!;
            Assert.Equal(0, Reads());
            Assert.True(listing.Partial);
            var whole = OnFile("", f => PowerShellExecutionEngine.ConvertToObjectData(f, []))!;
            Assert.Equal(1, Reads());
            Assert.Null(whole.Partial);
            Assert.Equal("r", whole.Properties["Root"]);
        }
        finally { rs.Invoke("Remove-TypeData -TypeName System.IO.FileInfo; Update-TypeData"); }
    }

    [Fact]
    public void AMemberAddedToTheObject_IsKept_WhateverItsName()
    {
        var row = OnFile("$f.PSObject.Properties.Add([psnoteproperty]::new('Root', 'mine'))",
            f => PowerShellExecutionEngine.ConvertToObjectData(f, [], listingRow: true))!;
        Assert.Equal("mine", row.Properties["Root"]);
        Assert.False(row.Properties.ContainsKey("VersionInfo"));
    }

    private static int Bytes(ObjectData row) => JsonSerializer.SerializeToUtf8Bytes(row, JsonRpcProtocol.SerializerOptions).Length;

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("sub")]
    public void AFileSystemRow_KeepsWhatTheListingReads_AndDropsTheRest(string name)
    {
        var full = Row(name);
        var trimmed = ListingRows.Trim(full);

        foreach (var kept in new[] { "Name", "FullName", "Mode", "LastWriteTime", "Attributes", "LinkType" })
            if (full.Properties.ContainsKey(kept)) Assert.True(trimmed.Properties.ContainsKey(kept), kept);
        if (full.Properties.ContainsKey("Length")) Assert.True(trimmed.Properties.ContainsKey("Length"));
        Assert.True(full.Properties.ContainsKey("LastWriteTimeUtc"), "the full row carries the UTC duplicate");
        Assert.Empty(trimmed.Properties.Keys.Intersect(ListingRows.DroppedMembers.Except(["FullName"])));

        Assert.True(trimmed.Partial);
        Assert.Null(full.Partial);

        // Everything else about the row is the same; the full row is not changed under its holder.
        Assert.Equal(full.Path, trimmed.Path);
        Assert.Equal(full.Actions, trimmed.Actions);
        Assert.Equal(full.ColumnValues, trimmed.ColumnValues);
        Assert.True(full.Properties.ContainsKey("LastWriteTimeUtc"));

        Assert.True(Bytes(trimmed) * 10 < Bytes(full) * 7, $"trimmed {Bytes(trimmed)} bytes of {Bytes(full)}");
        Assert.Equal(Bytes(trimmed), Bytes(ListingRows.Trim(trimmed)));
    }

    [Fact]
    public void AMemberARowActionNames_IsKept()
    {
        var full = Row("notes.txt") with { };
        var named = full with
        {
            Actions = [.. full.Actions, new ObjectAction { Icon = "x", Label = "Dir", Title = "Dir", ActionType = "execute", Value = "Set-Location", Arguments = ["DirectoryName"] }],
        };
        Assert.True(ListingRows.Trim(named).Properties.ContainsKey("DirectoryName"));
        Assert.False(ListingRows.Trim(full).Properties.ContainsKey("DirectoryName"));
    }

    [Fact]
    public void ARowThatIsNotAFileSystemEntry_IsAsItWas()
    {
        var row = new ObjectData
        {
            Id = "1", TypeName = "T", DisplayName = "d", Kind = ObjectKind.Generic,
            Properties = new() { ["Parent"] = "p", ["CreationTime"] = "t" },
        };
        Assert.Same(row, ListingRows.Trim(row));
    }
}
