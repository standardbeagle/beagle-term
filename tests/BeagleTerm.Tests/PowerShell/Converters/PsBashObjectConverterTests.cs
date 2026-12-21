using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Converters;
using Xunit;
using static BeagleTerm.Tests.PowerShell.Converters.ConverterTestHelpers;

namespace BeagleTerm.Tests.PowerShell.Converters;

[Trait("Category", "Converters")]
public class PsBashObjectConverterTests
{
    private readonly PsBashObjectConverter _sut = new();

    // ---- PSTypeName Detection ----

    [Fact]
    public void TryConvert_LsEntry_ReturnsFileEntryKind_AndFileGridWidget()
    {
        var psObject = CreatePsObject("PsBash.LsEntry", new
        {
            Name = "test.txt",
            FullPath = "/home/user/test.txt",
            IsDirectory = false,
            SizeBytes = 1536L,
            Permissions = "-rw-r--r--",
            LinkCount = 1,
            Owner = "user",
            Group = "users",
            LastModified = "2024-01-15 10:30:00",
            BashText = "-rw-r--r-- 1 user users 1536 Jan 15 10:30 test.txt"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.FileEntry, result.Kind);
        Assert.Equal("fileGrid", result.Widget);
        Assert.Equal("test.txt", result.DisplayName);
    }

    [Fact]
    public void TryConvert_LsEntry_Directory_IsExpandable()
    {
        var psObject = CreatePsObject("PsBash.LsEntry", new
        {
            Name = "src",
            FullPath = "/home/user/src",
            IsDirectory = true,
            SizeBytes = 4096L,
            Permissions = "drwxr-xr-x",
            LinkCount = 2,
            Owner = "user",
            Group = "users",
            LastModified = "2024-01-15",
            BashText = "drwxr-xr-x 2 user users 4096 Jan 15 10:30 src"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.True(result.IsExpandable);
        Assert.Equal("/home/user/src", result.Path);
    }

    [Fact]
    public void TryConvert_LsEntry_HasExpectedColumns()
    {
        var psObject = CreatePsObject("PsBash.LsEntry", new
        {
            Name = "file.txt",
            FullPath = "/work/file.txt",
            IsDirectory = false,
            SizeBytes = 100L,
            Permissions = "-rw-r--r--",
            LinkCount = 1,
            Owner = "root",
            Group = "root",
            LastModified = "2024-01-15",
            BashText = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "Permissions");
        Assert.Contains(result.Columns, c => c.Name == "Owner");
        Assert.Contains(result.Columns, c => c.Name == "Size");
        Assert.Contains(result.Columns, c => c.Name == "Modified");
    }

    [Fact]
    public void TryConvert_LsEntry_SizeFormatted()
    {
        var psObject = CreatePsObject("PsBash.LsEntry", new
        {
            Name = "big.bin",
            FullPath = "/work/big.bin",
            IsDirectory = false,
            SizeBytes = 1572864L, // 1.5 MB
            Permissions = "-rw-r--r--",
            LinkCount = 1,
            Owner = "user",
            Group = "users",
            LastModified = "2024-01-15",
            BashText = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var sizeIdx = result.Columns.FindIndex(c => c.Name == "Size");
        Assert.Equal("1.5 MB", result.ColumnValues[sizeIdx]);
    }

    // ---- PsEntry ----

    [Fact]
    public void TryConvert_PsEntry_ReturnsProcessEntryKind_AndProcessGridWidget()
    {
        var psObject = CreatePsObject("PsBash.PsEntry", new
        {
            PID = 1234,
            PPID = 1,
            User = "root",
            CPU = 5.2,
            Memory = 1.3,
            MemoryMB = 128.5,
            VSZ = 1024000L,
            RSS = 65536L,
            TTY = "pts/0",
            Stat = "Ss",
            Start = "10:30",
            Time = "0:05",
            Command = "bash",
            CommandLine = "/bin/bash --login",
            ProcessName = "bash",
            WorkingSet = 67108864L,
            BashText = "root      1234  5.2  1.3 1024000 65536 pts/0 Ss 10:30 0:05 bash"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.ProcessEntry, result.Kind);
        Assert.Equal("processGrid", result.Widget);
        Assert.Contains("bash", result.DisplayName);
        Assert.Contains("1234", result.DisplayName);
    }

    [Fact]
    public void TryConvert_PsEntry_HasExpectedColumns()
    {
        var psObject = CreatePsObject("PsBash.PsEntry", new
        {
            PID = 1, PPID = 0, User = "root", CPU = 0.0, Memory = 0.0,
            MemoryMB = 0.0, VSZ = 0L, RSS = 0L, TTY = "?", Stat = "S",
            Start = "", Time = "", Command = "init", CommandLine = "/sbin/init",
            ProcessName = "init", WorkingSet = 0L, BashText = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "PID");
        Assert.Contains(result.Columns, c => c.Name == "User");
        Assert.Contains(result.Columns, c => c.Name == "CPU");
        Assert.Contains(result.Columns, c => c.Name == "Memory");
        Assert.Contains(result.Columns, c => c.Name == "RSS");
        Assert.Contains(result.Columns, c => c.Name == "Command");
    }

    [Fact]
    public void TryConvert_PsEntry_HasKillAction()
    {
        var psObject = CreatePsObject("PsBash.PsEntry", new
        {
            PID = 999, PPID = 1, User = "user", CPU = 0.0, Memory = 0.0,
            MemoryMB = 0.0, VSZ = 0L, RSS = 0L, TTY = "?", Stat = "R",
            Start = "", Time = "", Command = "loop", CommandLine = "./loop",
            ProcessName = "loop", WorkingSet = 0L, BashText = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Actions, a => a.Label == "Kill");
    }

    // ---- FindEntry ----

    [Fact]
    public void TryConvert_FindEntry_ReturnsFileEntryKind_AndFileGridWidget()
    {
        var psObject = CreatePsObject("PsBash.FindEntry", new
        {
            Path = "./src/main.cs",
            Name = "main.cs",
            FullPath = "/home/user/project/src/main.cs",
            IsDirectory = false,
            SizeBytes = 2048L,
            Permissions = "-rw-r--r--",
            LinkCount = 1,
            Owner = "user",
            Group = "users",
            LastModified = "2024-01-15",
            BashText = "./src/main.cs"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.FileEntry, result.Kind);
        Assert.Equal("fileGrid", result.Widget);
        Assert.Equal("./src/main.cs", result.DisplayName);
    }

    [Fact]
    public void TryConvert_FindEntry_UsesPathColumn()
    {
        var psObject = CreatePsObject("PsBash.FindEntry", new
        {
            Path = "./deep/nested/file.txt",
            Name = "file.txt",
            FullPath = "/abs/deep/nested/file.txt",
            IsDirectory = false,
            SizeBytes = 100L,
            Permissions = "-rw-r--r--",
            LinkCount = 1,
            Owner = "user",
            Group = "users",
            LastModified = "2024-01-15",
            BashText = "./deep/nested/file.txt"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Path");
        var pathIdx = result.Columns.FindIndex(c => c.Name == "Path");
        Assert.Equal("./deep/nested/file.txt", result.ColumnValues[pathIdx]);
    }

    // ---- GrepMatch ----

    [Fact]
    public void TryConvert_GrepMatch_ReturnsFileSearchResultKind_AndFileGridWidget()
    {
        var psObject = CreatePsObject("PsBash.GrepMatch", new
        {
            FileName = "config.json",
            LineNumber = 15,
            Line = "\"port\": 8080",
            BashText = "config.json:15:\"port\": 8080"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.FileSearchResult, result.Kind);
        Assert.Equal("fileGrid", result.Widget);
        Assert.Contains("config.json", result.DisplayName);
        Assert.Contains(":15", result.DisplayName);
    }

    [Fact]
    public void TryConvert_GrepMatch_HasExpectedColumns()
    {
        var psObject = CreatePsObject("PsBash.GrepMatch", new
        {
            FileName = "app.js",
            LineNumber = 42,
            Line = "function main()",
            BashText = "app.js:42:function main()"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "FileName");
        Assert.Contains(result.Columns, c => c.Name == "LineNumber");
        Assert.Contains(result.Columns, c => c.Name == "Line");
    }

    // ---- StatEntry ----

    [Fact]
    public void TryConvert_StatEntry_ReturnsFileEntryKind_WithOctalPerms()
    {
        var psObject = CreatePsObject("PsBash.StatEntry", new
        {
            Name = "script.sh",
            FullPath = "/home/user/script.sh",
            IsDirectory = false,
            SizeBytes = 512L,
            Permissions = "-rwxr-xr-x",
            OctalPerms = "0755",
            LinkCount = 1,
            Owner = "user",
            Group = "users",
            Inode = 12345L,
            Blocks = 8L,
            Device = "sda1",
            LastModified = "2024-01-15",
            MtimeEpoch = 1705315200L,
            AccessTime = "2024-01-16",
            AtimeEpoch = 1705401600L,
            BashText = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.FileEntry, result.Kind);
        Assert.Equal("fileGrid", result.Widget);
        Assert.Contains(result.Columns, c => c.Name == "OctalPerms");
    }

    // ---- DuEntry ----

    [Fact]
    public void TryConvert_DuEntry_ReturnsDiskUsageEntryKind_AndFileGridWidget()
    {
        var psObject = CreatePsObject("PsBash.DuEntry", new
        {
            Size = 150L,
            SizeBytes = 153600L,
            SizeHuman = "150 KB",
            Path = "./node_modules",
            Depth = 0,
            IsTotal = false,
            BashText = "150\t./node_modules"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.DiskUsageEntry, result.Kind);
        Assert.Equal("fileGrid", result.Widget);
        Assert.Contains("node_modules", result.DisplayName);
        Assert.Contains("150 KB", result.DisplayName);
    }

    // ---- WcResult (Generic fallback) ----

    [Fact]
    public void TryConvert_WcResult_ReturnsGenericKind_NoWidget()
    {
        var psObject = CreatePsObject("PsBash.WcResult", new
        {
            Lines = 42,
            Words = 200,
            Bytes = 1500,
            FileName = "readme.md",
            BashText = "  42  200 1500 readme.md"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.Generic, result.Kind);
        Assert.Null(result.Widget);
    }

    [Fact]
    public void TryConvert_WcResult_UsesBashTextAsDisplayName()
    {
        var psObject = CreatePsObject("PsBash.WcResult", new
        {
            Lines = 10,
            Words = 50,
            Bytes = 300,
            FileName = "file.txt",
            BashText = "  10   50  300 file.txt"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("  10   50  300 file.txt", result.DisplayName);
    }

    // ---- TextOutput ----

    [Fact]
    public void TryConvert_TextOutput_ReturnsBashTextOutputKind()
    {
        var psObject = CreatePsObject("PsBash.TextOutput", new
        {
            Text = "Hello from bash",
            BashText = "Hello from bash"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.BashTextOutput, result.Kind);
    }

    [Fact]
    public void TryConvert_TextOutput_UsesTextPropertyAsDisplayName()
    {
        var psObject = CreatePsObject("PsBash.TextOutput", new
        {
            Text = "curl output: 200 OK",
            BashText = "curl output: 200 OK"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("curl output: 200 OK", result.DisplayName);
    }

    [Fact]
    public void TryConvert_TextOutput_HasNoColumns()
    {
        var psObject = CreatePsObject("PsBash.TextOutput", new
        {
            Text = "some text",
            BashText = "some text"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Empty(result.Columns);
        Assert.Empty(result.ColumnValues);
    }

    [Fact]
    public void TryConvert_TextOutput_HasNoWidget()
    {
        var psObject = CreatePsObject("PsBash.TextOutput", new
        {
            Text = "some text",
            BashText = "some text"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Null(result.Widget);
    }

    [Fact]
    public void TryConvert_TextOutput_FallsBackToBashTextWhenTextMissing()
    {
        var psObject = CreatePsObject("PsBash.TextOutput", new
        {
            BashText = "fallback text"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("fallback text", result.DisplayName);
    }

    // ---- Non-PsBash types ignored ----

    [Fact]
    public void TryConvert_NonPsBashType_ReturnsNull()
    {
        var psObject = CreatePsObject("BeagleFileEntry", new { Name = "test" });

        var result = _sut.TryConvert(psObject);

        Assert.Null(result);
    }

    [Fact]
    public void TryConvert_PlainPSObject_ReturnsNull()
    {
        var psObject = new PSObject("hello");

        var result = _sut.TryConvert(psObject);

        Assert.Null(result);
    }

    // ---- Properties preserved ----

    [Fact]
    public void TryConvert_LsEntry_PropertiesExtracted()
    {
        var psObject = CreatePsObject("PsBash.LsEntry", new
        {
            Name = "test.txt",
            FullPath = "/work/test.txt",
            IsDirectory = false,
            SizeBytes = 100L,
            Permissions = "-rw-r--r--",
            LinkCount = 1,
            Owner = "user",
            Group = "group",
            LastModified = "2024-01-15",
            BashText = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.True(result.Properties.ContainsKey("Name"));
        Assert.True(result.Properties.ContainsKey("SizeBytes"));
        Assert.True(result.Properties.ContainsKey("Owner"));
    }

    // ---- Column alignment ----

    [Fact]
    public void TryConvert_LsEntry_SizeColumn_AlignedRight()
    {
        var psObject = CreatePsObject("PsBash.LsEntry", new
        {
            Name = "file", FullPath = "/file", IsDirectory = false,
            SizeBytes = 0L, Permissions = "", LinkCount = 0,
            Owner = "", Group = "", LastModified = "", BashText = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var sizeCol = result.Columns.First(c => c.Name == "Size");
        Assert.Equal(ColumnAlign.Right, sizeCol.Align);
    }

    [Fact]
    public void TryConvert_PsEntry_NumericColumns_AlignedRight()
    {
        var psObject = CreatePsObject("PsBash.PsEntry", new
        {
            PID = 1, PPID = 0, User = "", CPU = 0.0, Memory = 0.0,
            MemoryMB = 0.0, VSZ = 0L, RSS = 0L, TTY = "", Stat = "",
            Start = "", Time = "", Command = "test", CommandLine = "",
            ProcessName = "", WorkingSet = 0L, BashText = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var pidCol = result.Columns.First(c => c.Name == "PID");
        var cpuCol = result.Columns.First(c => c.Name == "CPU");
        var rssCol = result.Columns.First(c => c.Name == "RSS");

        Assert.Equal(ColumnAlign.Right, pidCol.Align);
        Assert.Equal(ColumnAlign.Right, cpuCol.Align);
        Assert.Equal(ColumnAlign.Right, rssCol.Align);
    }

    [Fact]
    public void TryConvert_GrepMatch_LineNumberColumn_AlignedRight()
    {
        var psObject = CreatePsObject("PsBash.GrepMatch", new
        {
            FileName = "file", LineNumber = 1, Line = "text", BashText = ""
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var lineCol = result.Columns.First(c => c.Name == "LineNumber");
        Assert.Equal(ColumnAlign.Right, lineCol.Align);
    }
}
