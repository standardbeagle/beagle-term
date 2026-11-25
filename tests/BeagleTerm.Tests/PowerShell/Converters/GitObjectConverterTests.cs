using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Converters;
using Xunit;
using static BeagleTerm.Tests.PowerShell.Converters.ConverterTestHelpers;

namespace BeagleTerm.Tests.PowerShell.Converters;

[Trait("Category", "Converters")]
public class GitObjectConverterTests
{
    private readonly GitObjectConverter _sut = new();

    // ---- PSTypeName Detection ----

    [Theory]
    [InlineData("BeagleGitCommit", ObjectKind.GitCommit, null)]
    [InlineData("BeagleGitBranch", ObjectKind.GitBranch, null)]
    [InlineData("BeagleGitRemote", ObjectKind.GitRemote, null)]
    [InlineData("BeagleGitStatus", ObjectKind.GitStatus, "gitStatus")]
    [InlineData("BeagleGitDiff", ObjectKind.GitDiff, null)]
    [InlineData("BeagleGitStash", ObjectKind.GitStash, null)]
    [InlineData("BeagleGitReflog", ObjectKind.GitReflog, null)]
    [InlineData("BeagleGitBlame", ObjectKind.GitBlame, "gitBlame")]
    [InlineData("BeagleGitTag", ObjectKind.GitTag, null)]
    [InlineData("BeagleGitDag", ObjectKind.GitDag, "gitDag")]
    [InlineData("BeagleGitBisect", ObjectKind.GitBisect, "gitBisect")]
    public void TryConvert_GitTypes_ReturnsCorrectKindAndWidget(string typeName, ObjectKind expectedKind, string? expectedWidget)
    {
        var psObject = CreatePsObject(typeName, new { Name = "test", ShortHash = "abc123" });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(expectedKind, result.Kind);
        Assert.Equal(expectedWidget, result.Widget);
    }

    [Fact]
    public void TryConvert_UnknownTypeName_ReturnsNull()
    {
        var psObject = CreatePsObject("SomeOtherType", new { Name = "test" });

        var result = _sut.TryConvert(psObject);

        Assert.Null(result);
    }

    // ---- GitCommit ----

    [Fact]
    public void TryConvert_GitCommit_DisplayName_ContainsHashAndSubject()
    {
        var psObject = CreatePsObject("BeagleGitCommit", new
        {
            ShortHash = "abc1234",
            Subject = "Add new feature",
            Author = "John Doe",
            AuthorDate = "2024-01-15 10:30"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("abc1234", result.DisplayName);
        Assert.Contains("Add new feature", result.DisplayName);
    }

    [Fact]
    public void TryConvert_GitCommit_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleGitCommit", new
        {
            ShortHash = "abc",
            Subject = "Test",
            Author = "Author",
            AuthorDate = "2024-01-15"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "ShortHash");
        Assert.Contains(result.Columns, c => c.Name == "Subject");
        Assert.Contains(result.Columns, c => c.Name == "Author");
        Assert.Contains(result.Columns, c => c.Name == "AuthorDate");
    }

    // ---- GitBranch ----

    [Fact]
    public void TryConvert_GitBranch_DisplayName_IsBranchName()
    {
        var psObject = CreatePsObject("BeagleGitBranch", new
        {
            Name = "feature/new-ui",
            IsCurrent = "True",
            TrackingBranch = "origin/feature/new-ui",
            Ahead = "2",
            Behind = "0"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("feature/new-ui", result.DisplayName);
    }

    [Fact]
    public void TryConvert_GitBranch_CurrentBranch_HasStarIndicator()
    {
        var psObject = CreatePsObject("BeagleGitBranch", new
        {
            Name = "main",
            IsCurrent = "True",
            TrackingBranch = "origin/main",
            Ahead = "0",
            Behind = "1"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var indicatorIdx = result.Columns.FindIndex(c => c.Name == "Indicator");
        Assert.Equal("*", result.ColumnValues[indicatorIdx]);
    }

    [Fact]
    public void TryConvert_GitBranch_NonCurrentBranch_HasSpaceIndicator()
    {
        var psObject = CreatePsObject("BeagleGitBranch", new
        {
            Name = "develop",
            IsCurrent = "False",
            TrackingBranch = "origin/develop",
            Ahead = "0",
            Behind = "0"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var indicatorIdx = result.Columns.FindIndex(c => c.Name == "Indicator");
        Assert.Equal(" ", result.ColumnValues[indicatorIdx]);
    }

    // ---- GitRemote ----

    [Fact]
    public void TryConvert_GitRemote_DisplayName_IsRemoteName()
    {
        var psObject = CreatePsObject("BeagleGitRemote", new
        {
            Name = "upstream",
            FetchUrl = "https://github.com/original/repo.git",
            PushUrl = "https://github.com/original/repo.git"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("upstream", result.DisplayName);
    }

    [Fact]
    public void TryConvert_GitRemote_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleGitRemote", new
        {
            Name = "origin",
            FetchUrl = "https://github.com/user/repo.git",
            PushUrl = "https://github.com/user/repo.git"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "FetchUrl");
        Assert.Contains(result.Columns, c => c.Name == "PushUrl");
    }

    // ---- GitStatus ----

    [Fact]
    public void TryConvert_GitStatus_DisplayName_ContainsBranch()
    {
        var psObject = CreatePsObject("BeagleGitStatus", new
        {
            Branch = "main",
            TrackingBranch = "origin/main",
            Ahead = "3",
            Behind = "0",
            StagedCount = "5",
            UnstagedCount = "2",
            UntrackedCount = "1"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("main", result.DisplayName);
    }

    [Fact]
    public void TryConvert_GitStatus_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleGitStatus", new
        {
            Branch = "main",
            TrackingBranch = "",
            Ahead = "0",
            Behind = "0",
            StagedCount = "0",
            UnstagedCount = "0",
            UntrackedCount = "0"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Branch");
        Assert.Contains(result.Columns, c => c.Name == "TrackingBranch");
        Assert.Contains(result.Columns, c => c.Name == "Ahead");
        Assert.Contains(result.Columns, c => c.Name == "Behind");
        Assert.Contains(result.Columns, c => c.Name == "StagedCount");
        Assert.Contains(result.Columns, c => c.Name == "UnstagedCount");
        Assert.Contains(result.Columns, c => c.Name == "UntrackedCount");
    }

    // ---- GitDiff ----

    [Fact]
    public void TryConvert_GitDiff_DisplayName_IsPath()
    {
        var psObject = CreatePsObject("BeagleGitDiff", new
        {
            Path = "src/Program.cs",
            Insertions = "25",
            Deletions = "10"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("src/Program.cs", result.DisplayName);
    }

    // ---- GitStash ----

    [Fact]
    public void TryConvert_GitStash_DisplayName_IsMessage()
    {
        var psObject = CreatePsObject("BeagleGitStash", new
        {
            Index = "0",
            Message = "WIP: feature implementation",
            Branch = "main",
            Date = "2024-01-15"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("WIP: feature implementation", result.DisplayName);
    }

    [Fact]
    public void TryConvert_GitStash_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleGitStash", new
        {
            Index = "1",
            Message = "Test stash",
            Branch = "develop",
            Date = "2024-01-15"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Index");
        Assert.Contains(result.Columns, c => c.Name == "Message");
        Assert.Contains(result.Columns, c => c.Name == "Branch");
        Assert.Contains(result.Columns, c => c.Name == "Date");
    }

    // ---- GitReflog ----

    [Fact]
    public void TryConvert_GitReflog_DisplayName_IsMessage()
    {
        var psObject = CreatePsObject("BeagleGitReflog", new
        {
            Hash = "abc1234",
            Action = "commit",
            Message = "Add new feature",
            Date = "2024-01-15"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("Add new feature", result.DisplayName);
    }

    [Fact]
    public void TryConvert_GitReflog_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleGitReflog", new
        {
            Hash = "hash",
            Action = "reset",
            Message = "Reset to HEAD~1",
            Date = "2024-01-15"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Hash");
        Assert.Contains(result.Columns, c => c.Name == "Action");
        Assert.Contains(result.Columns, c => c.Name == "Message");
        Assert.Contains(result.Columns, c => c.Name == "Date");
    }

    // ---- GitTag ----

    [Fact]
    public void TryConvert_GitTag_DisplayName_IsTagName()
    {
        var psObject = CreatePsObject("BeagleGitTag", new
        {
            Name = "v2.0.0",
            Hash = "abc1234",
            Tagger = "Jane Doe",
            Date = "2024-01-15",
            IsAnnotated = "True"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("v2.0.0", result.DisplayName);
    }

    [Fact]
    public void TryConvert_GitTag_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleGitTag", new
        {
            Name = "v1.0.0",
            Hash = "hash",
            Tagger = "tagger",
            Date = "2024-01-15",
            IsAnnotated = "False"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "Hash");
        Assert.Contains(result.Columns, c => c.Name == "Tagger");
        Assert.Contains(result.Columns, c => c.Name == "Date");
        Assert.Contains(result.Columns, c => c.Name == "IsAnnotated");
    }

    // ---- GitBlame ----

    [Fact]
    public void TryConvert_GitBlame_DisplayName_IsLine()
    {
        var psObject = CreatePsObject("BeagleGitBlame", new
        {
            Line = "1",
            Commit = "abc123",
            Author = "John"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("1", result.DisplayName);
    }

    // ---- GitDag ----

    [Fact]
    public void TryConvert_GitDag_DisplayName_IsGitDag()
    {
        var psObject = CreatePsObject("BeagleGitDag", new { });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal("Git DAG", result.DisplayName);
    }

    /// <summary>
    /// The graph panel reads <c>Nodes[i].Refs</c>, <c>.Parents</c>, <c>.Column</c>. The table
    /// conversion turned each node into its <c>@{Hash=…}</c> string and kept ten of them, so every
    /// node's Refs was undefined in the widget and the panel never rendered (Show-GitDag "spinning").
    /// </summary>
    [Fact]
    public void TryConvert_GitDag_KeepsEveryNodeAsAnObject()
    {
        var nodes = new List<PSObject>();
        for (var i = 0; i < 30; i++)
        {
            var node = new PSObject();
            node.Properties.Add(new PSNoteProperty("Hash", $"h{i}"));
            node.Properties.Add(new PSNoteProperty("Parents", new List<string> { $"h{i + 1}" }));
            node.Properties.Add(new PSNoteProperty("Refs", i == 0 ? new List<string> { "HEAD -> main" } : new List<string>()));
            node.Properties.Add(new PSNoteProperty("Column", 0));
            nodes.Add(node);
        }
        var dag = new PSObject();
        dag.Properties.Add(new PSNoteProperty("RepoPath", "/repo"));
        dag.Properties.Add(new PSNoteProperty("Nodes", nodes.ToArray()));
        dag.Properties.Add(new PSNoteProperty("MaxColumns", 1));
        dag.TypeNames.Insert(0, "BeagleGitDag");

        var result = _sut.TryConvert(dag);

        Assert.NotNull(result);
        Assert.Equal("/repo", result.Properties["RepoPath"]);
        var converted = Assert.IsType<List<object?>>(result.Properties["Nodes"]);
        Assert.Equal(30, converted.Count);
        var first = Assert.IsType<Dictionary<string, object?>>(converted[0]);
        Assert.Equal("h0", first["Hash"]);
        Assert.Equal(0, first["Column"]);
        Assert.Equal(new List<object?> { "h1" }, first["Parents"]);
        Assert.Equal(new List<object?> { "HEAD -> main" }, first["Refs"]);
        var last = Assert.IsType<Dictionary<string, object?>>(converted[29]);
        Assert.Empty(Assert.IsType<List<object?>>(last["Refs"]));
    }

    [Fact]
    public void TryConvert_TableKind_StillFlattensNestedValuesForItsCells()
    {
        var inner = new PSObject();
        inner.Properties.Add(new PSNoteProperty("k", "v"));
        var commit = new PSObject();
        commit.Properties.Add(new PSNoteProperty("ShortHash", "abc"));
        commit.Properties.Add(new PSNoteProperty("Nested", inner));
        commit.TypeNames.Insert(0, "BeagleGitCommit");

        var result = _sut.TryConvert(commit);

        Assert.NotNull(result);
        Assert.IsType<string>(result.Properties["Nested"]);
    }

    // ---- GitBisect ----

    [Fact]
    public void TryConvert_GitBisect_DisplayName_ContainsStatus()
    {
        var psObject = CreatePsObject("BeagleGitBisect", new
        {
            Status = "Bisecting",
            Current = "abc1234",
            StepsRemaining = "5",
            Good = "def5678",
            Bad = "xyz9999"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("Bisecting", result.DisplayName);
    }

    [Fact]
    public void TryConvert_GitBisect_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleGitBisect", new
        {
            Status = "Bisecting",
            Current = "abc",
            StepsRemaining = "3",
            Good = "good",
            Bad = "bad"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Status");
        Assert.Contains(result.Columns, c => c.Name == "Current");
        Assert.Contains(result.Columns, c => c.Name == "StepsRemaining");
        Assert.Contains(result.Columns, c => c.Name == "Good");
        Assert.Contains(result.Columns, c => c.Name == "Bad");
    }

    // ---- Column Alignment ----

    [Fact]
    public void TryConvert_GitCommit_NumericColumns_AlignedRight()
    {
        // Git commit doesn't have numeric columns but we check the alignment
        var psObject = CreatePsObject("BeagleGitCommit", new
        {
            ShortHash = "abc",
            Subject = "test",
            Author = "author",
            AuthorDate = "date"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        // All columns are left-aligned for commits
        foreach (var col in result.Columns)
        {
            Assert.Equal(ColumnAlign.Left, col.Align);
        }
    }

    [Fact]
    public void TryConvert_GitBranch_NumericColumns_AlignedRight()
    {
        var psObject = CreatePsObject("BeagleGitBranch", new
        {
            Name = "branch",
            IsCurrent = "False",
            TrackingBranch = "",
            Ahead = "5",
            Behind = "3"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var aheadCol = result.Columns.First(c => c.Name == "Ahead");
        var behindCol = result.Columns.First(c => c.Name == "Behind");

        Assert.Equal(ColumnAlign.Right, aheadCol.Align);
        Assert.Equal(ColumnAlign.Right, behindCol.Align);
    }

}
