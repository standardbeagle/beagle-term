using System.Text.Json;
using BeagleTerm.Services.Diagnostics;
using Xunit;

namespace BeagleTerm.Tests.Services.Diagnostics;

/// <summary>
/// Unit tests for <see cref="BeagleTrace"/>.
/// Covers env parsing, category gating, zero-cost-when-off contract, and JSONL shape.
///
/// NOTE: BeagleTrace holds process-wide state (parsed mask, JSONL writer). Tests use
/// <see cref="BeagleTrace.ResetForTests"/> between cases and serialize via the xUnit
/// Collection fixture below to avoid interleaving.
/// </summary>
[Collection("BeagleTrace")]
public sealed class BeagleTraceTests : IDisposable
{
    private readonly TestTempDir _tempDir = TestTempDir.Create("trace-tests");

    public BeagleTraceTests()
    {
        BeagleTrace.ResetForTests();
        BeagleTrace.EnvReaderForTests = () => null;
        BeagleTrace.FilePathFactoryForTests = (pid, utc) =>
            Path.Combine(_tempDir.Path, $"beagle-trace-{pid}-{utc:yyyyMMdd}.jsonl");
    }

    public void Dispose()
    {
        BeagleTrace.EnvReaderForTests = null;
        BeagleTrace.FilePathFactoryForTests = null;
        BeagleTrace.ResetForTests();
        _tempDir.Dispose();
    }

    [Fact]
    public void IsEnabled_WhenEnvVarUnset_AllCategoriesDisabled()
    {
        BeagleTrace.EnvReaderForTests = () => null;
        BeagleTrace.ResetForTests();

        Assert.False(BeagleTrace.IsEnabled(BeagleTrace.Category.Routing));
        Assert.False(BeagleTrace.IsEnabled(BeagleTrace.Category.Pty));
        Assert.False(BeagleTrace.IsEnabled(BeagleTrace.Category.Bridge));
        Assert.False(BeagleTrace.IsEnabled(BeagleTrace.Category.Auth));
        Assert.False(BeagleTrace.IsEnabled(BeagleTrace.Category.Transport));
        Assert.False(BeagleTrace.IsEnabled(BeagleTrace.Category.All));
    }

    [Fact]
    public void IsEnabled_WhenEnvVarEmpty_AllCategoriesDisabled()
    {
        BeagleTrace.EnvReaderForTests = () => "";
        BeagleTrace.ResetForTests();

        Assert.False(BeagleTrace.IsEnabled(BeagleTrace.Category.Routing));
    }

    [Theory]
    [InlineData("routing", BeagleTrace.Category.Routing)]
    [InlineData("ROUTING", BeagleTrace.Category.Routing)]
    [InlineData("Routing", BeagleTrace.Category.Routing)]
    [InlineData("pty", BeagleTrace.Category.Pty)]
    [InlineData("bridge", BeagleTrace.Category.Bridge)]
    [InlineData("auth", BeagleTrace.Category.Auth)]
    [InlineData("transport", BeagleTrace.Category.Transport)]
    public void IsEnabled_SingleCategory_MatchesCaseInsensitive(string envValue, BeagleTrace.Category expected)
    {
        BeagleTrace.EnvReaderForTests = () => envValue;
        BeagleTrace.ResetForTests();

        Assert.True(BeagleTrace.IsEnabled(expected));
        // Any other category should not be enabled.
        foreach (BeagleTrace.Category cat in Enum.GetValues<BeagleTrace.Category>())
        {
            if (cat == BeagleTrace.Category.None || cat == BeagleTrace.Category.All || cat == expected) continue;
            Assert.False(BeagleTrace.IsEnabled(cat), $"category {cat} should not be enabled for env={envValue}");
        }
    }

    [Fact]
    public void IsEnabled_Comma_ParsesMultipleCategories()
    {
        BeagleTrace.EnvReaderForTests = () => "routing, bridge";
        BeagleTrace.ResetForTests();

        Assert.True(BeagleTrace.IsEnabled(BeagleTrace.Category.Routing));
        Assert.True(BeagleTrace.IsEnabled(BeagleTrace.Category.Bridge));
        Assert.False(BeagleTrace.IsEnabled(BeagleTrace.Category.Pty));
    }

    [Fact]
    public void IsEnabled_All_EnablesEveryCategory()
    {
        BeagleTrace.EnvReaderForTests = () => "all";
        BeagleTrace.ResetForTests();

        Assert.True(BeagleTrace.IsEnabled(BeagleTrace.Category.Routing));
        Assert.True(BeagleTrace.IsEnabled(BeagleTrace.Category.Pty));
        Assert.True(BeagleTrace.IsEnabled(BeagleTrace.Category.Bridge));
        Assert.True(BeagleTrace.IsEnabled(BeagleTrace.Category.Auth));
        Assert.True(BeagleTrace.IsEnabled(BeagleTrace.Category.Transport));
        Assert.True(BeagleTrace.IsEnabled(BeagleTrace.Category.Perf));
    }

    [Fact]
    public void IsEnabled_UnknownToken_IgnoredSilently()
    {
        BeagleTrace.EnvReaderForTests = () => "routing,nonsense,pty";
        BeagleTrace.ResetForTests();

        Assert.True(BeagleTrace.IsEnabled(BeagleTrace.Category.Routing));
        Assert.True(BeagleTrace.IsEnabled(BeagleTrace.Category.Pty));
        Assert.False(BeagleTrace.IsEnabled(BeagleTrace.Category.Bridge));
    }

    [Fact]
    public void Emit_WhenDisabled_DoesNotCreateFile_NoAlloc()
    {
        // Zero-cost-when-off contract: Emit must not touch disk nor evaluate the detail factory
        // path. We approximate "no alloc" by checking no file is created AND a detail object
        // passed in is not used to create the file.
        BeagleTrace.EnvReaderForTests = () => null;
        BeagleTrace.ResetForTests();

        BeagleTrace.Emit(BeagleTrace.Category.Routing, "test", new { foo = 1 });
        BeagleTrace.Emit(BeagleTrace.Category.Bridge, "test2", new { bar = "baz" });

        Assert.Null(BeagleTrace.CurrentFilePathForTests);
        Assert.Empty(Directory.GetFiles(_tempDir.Path));
    }

    [Fact]
    public void Emit_WhenEnabled_WritesJsonLineWithSchema()
    {
        BeagleTrace.EnvReaderForTests = () => "routing";
        BeagleTrace.ResetForTests();

        BeagleTrace.Emit(BeagleTrace.Category.Routing, "bridge_notification",
            new { sessionId = "s1", executionId = "x1", method = "sm.output" });

        var files = Directory.GetFiles(_tempDir.Path);
        Assert.Single(files);

        var content = File.ReadAllText(files[0]).TrimEnd('\n');
        Assert.EndsWith("}", content);
        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        // Schema: ts, pid, category, op, + flattened detail
        Assert.Equal(JsonValueKind.String, root.GetProperty("ts").ValueKind);
        Assert.Equal(Environment.ProcessId, root.GetProperty("pid").GetInt32());
        Assert.Equal("routing", root.GetProperty("category").GetString());
        Assert.Equal("bridge_notification", root.GetProperty("op").GetString());
        Assert.Equal("s1", root.GetProperty("sessionId").GetString());
        Assert.Equal("x1", root.GetProperty("executionId").GetString());
        Assert.Equal("sm.output", root.GetProperty("method").GetString());
    }

    [Fact]
    public void Emit_CategoryNotInMask_SkipsWrite()
    {
        BeagleTrace.EnvReaderForTests = () => "routing";
        BeagleTrace.ResetForTests();

        BeagleTrace.Emit(BeagleTrace.Category.Pty, "pty_op", new { sessionId = "s1" });

        Assert.Empty(Directory.GetFiles(_tempDir.Path));
    }

    [Fact]
    public void Emit_MultipleEvents_AppendsOneLinePerEvent()
    {
        BeagleTrace.EnvReaderForTests = () => "routing";
        BeagleTrace.ResetForTests();

        BeagleTrace.Emit(BeagleTrace.Category.Routing, "op1");
        BeagleTrace.Emit(BeagleTrace.Category.Routing, "op2");
        BeagleTrace.Emit(BeagleTrace.Category.Routing, "op3");

        var files = Directory.GetFiles(_tempDir.Path);
        Assert.Single(files);
        var lines = File.ReadAllLines(files[0]);
        Assert.Equal(3, lines.Length);
        Assert.Contains("\"op\":\"op1\"", lines[0]);
        Assert.Contains("\"op\":\"op2\"", lines[1]);
        Assert.Contains("\"op\":\"op3\"", lines[2]);
    }

    [Fact]
    public void Emit_DetailCannotOverwriteReservedKeys()
    {
        BeagleTrace.EnvReaderForTests = () => "routing";
        BeagleTrace.ResetForTests();

        BeagleTrace.Emit(BeagleTrace.Category.Routing, "real_op",
            new { op = "fake_op", pid = -1, category = "fake_cat", ts = "fake_ts", extra = "keep" });

        var file = Directory.GetFiles(_tempDir.Path).Single();
        using var doc = JsonDocument.Parse(File.ReadAllText(file).TrimEnd('\n'));
        var root = doc.RootElement;

        Assert.Equal("real_op", root.GetProperty("op").GetString());
        Assert.Equal(Environment.ProcessId, root.GetProperty("pid").GetInt32());
        Assert.Equal("routing", root.GetProperty("category").GetString());
        Assert.Equal("keep", root.GetProperty("extra").GetString());
    }

    // ---- Emission-site smoke tests (iter-15 extension) ----
    // These tests capture the emission shape used by instrumented sites in
    // SmHandler, ProcessHandler, PtySessionManager, and WorkspaceConnectionManager.
    // They don't spin up infrastructure — they simulate the exact Emit call shape
    // each site uses, ensuring the JSONL schema stays stable for downstream tooling.

    [Fact]
    public void SmHandler_ExecuteStart_EmitsRoutingCategory()
    {
        BeagleTrace.EnvReaderForTests = () => "routing";
        BeagleTrace.ResetForTests();

        BeagleTrace.Emit(BeagleTrace.Category.Routing, "sm_execute_start", new
        {
            sessionId = "sm-123",
            executionId = "exec-abc",
            commandLength = 42,
        });

        var content = File.ReadAllText(Directory.GetFiles(_tempDir.Path).Single()).TrimEnd('\n');
        using var doc = JsonDocument.Parse(content);
        Assert.Equal("routing", doc.RootElement.GetProperty("category").GetString());
        Assert.Equal("sm_execute_start", doc.RootElement.GetProperty("op").GetString());
        Assert.Equal("sm-123", doc.RootElement.GetProperty("sessionId").GetString());
        Assert.Equal("exec-abc", doc.RootElement.GetProperty("executionId").GetString());
        Assert.Equal(42, doc.RootElement.GetProperty("commandLength").GetInt32());
    }

    [Fact]
    public void ProcessHandler_Spawn_EmitsRoutingCategory()
    {
        BeagleTrace.EnvReaderForTests = () => "routing";
        BeagleTrace.ResetForTests();

        BeagleTrace.Emit(BeagleTrace.Category.Routing, "process_spawn", new
        {
            sessionId = "sm-1",
            correlationId = "corr-9",
            commandLength = 8,
            cols = 80,
            rows = 24,
        });

        var content = File.ReadAllText(Directory.GetFiles(_tempDir.Path).Single()).TrimEnd('\n');
        using var doc = JsonDocument.Parse(content);
        Assert.Equal("process_spawn", doc.RootElement.GetProperty("op").GetString());
        Assert.Equal("corr-9", doc.RootElement.GetProperty("correlationId").GetString());
        Assert.Equal(80, doc.RootElement.GetProperty("cols").GetInt32());
    }

    [Fact]
    public void PtySessionManager_Create_EmitsPtyCategory()
    {
        BeagleTrace.EnvReaderForTests = () => "pty";
        BeagleTrace.ResetForTests();

        BeagleTrace.Emit(BeagleTrace.Category.Pty, "pty_create", new
        {
            sessionId = "pty-1",
            name = "bash-1",
            command = "/bin/bash",
            sessionPid = 4242,
        });

        var content = File.ReadAllText(Directory.GetFiles(_tempDir.Path).Single()).TrimEnd('\n');
        using var doc = JsonDocument.Parse(content);
        Assert.Equal("pty", doc.RootElement.GetProperty("category").GetString());
        Assert.Equal("pty_create", doc.RootElement.GetProperty("op").GetString());
        Assert.Equal(4242, doc.RootElement.GetProperty("sessionPid").GetInt32());
    }

    [Fact]
    public void PtySessionManager_Exit_EmitsPtyCategoryWithExitCode()
    {
        BeagleTrace.EnvReaderForTests = () => "pty";
        BeagleTrace.ResetForTests();

        BeagleTrace.Emit(BeagleTrace.Category.Pty, "pty_exit", new
        {
            sessionId = "pty-1",
            exitCode = (int?)0,
        });

        var content = File.ReadAllText(Directory.GetFiles(_tempDir.Path).Single()).TrimEnd('\n');
        using var doc = JsonDocument.Parse(content);
        Assert.Equal("pty_exit", doc.RootElement.GetProperty("op").GetString());
        Assert.Equal(0, doc.RootElement.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public void WorkspaceConnection_State_EmitsTransportCategory()
    {
        BeagleTrace.EnvReaderForTests = () => "transport";
        BeagleTrace.ResetForTests();

        BeagleTrace.Emit(BeagleTrace.Category.Transport, "connection_state", new
        {
            connectionKey = "user@host:22",
            state = "Connected",
            attempt = (int?)null,
        });

        var content = File.ReadAllText(Directory.GetFiles(_tempDir.Path).Single()).TrimEnd('\n');
        using var doc = JsonDocument.Parse(content);
        Assert.Equal("transport", doc.RootElement.GetProperty("category").GetString());
        Assert.Equal("connection_state", doc.RootElement.GetProperty("op").GetString());
        Assert.Equal("user@host:22", doc.RootElement.GetProperty("connectionKey").GetString());
        Assert.Equal("Connected", doc.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public void WorkspaceConnection_AuthPrompt_EmitsAuthCategory()
    {
        BeagleTrace.EnvReaderForTests = () => "auth";
        BeagleTrace.ResetForTests();

        BeagleTrace.Emit(BeagleTrace.Category.Auth, "auth_prompt", new
        {
            connectionKey = "user@host:22",
            host = "host",
        });

        var content = File.ReadAllText(Directory.GetFiles(_tempDir.Path).Single()).TrimEnd('\n');
        using var doc = JsonDocument.Parse(content);
        Assert.Equal("auth", doc.RootElement.GetProperty("category").GetString());
        Assert.Equal("auth_prompt", doc.RootElement.GetProperty("op").GetString());
    }

    [Fact]
    public void EmissionSites_DisabledByDefault_NoFileEmitted()
    {
        // Sanity check: each emission site's shape is skipped when its category is off.
        BeagleTrace.EnvReaderForTests = () => "bridge"; // only bridge
        BeagleTrace.ResetForTests();

        BeagleTrace.Emit(BeagleTrace.Category.Routing, "sm_execute_start", new { sessionId = "s" });
        BeagleTrace.Emit(BeagleTrace.Category.Routing, "process_spawn", new { sessionId = "s" });
        BeagleTrace.Emit(BeagleTrace.Category.Pty, "pty_create", new { sessionId = "s" });
        BeagleTrace.Emit(BeagleTrace.Category.Transport, "connection_state", new { connectionKey = "k" });
        BeagleTrace.Emit(BeagleTrace.Category.Auth, "auth_prompt", new { connectionKey = "k" });

        Assert.Empty(Directory.GetFiles(_tempDir.Path));
    }

    [Fact]
    public void DefaultFilePath_UsesTempPidDatePattern()
    {
        // The temp directory the product asks the OS for, pointed at this test's own (the collection runs alone,
        // so no other test reads the variable meanwhile).
        var variable = OperatingSystem.IsWindows() ? "TMP" : "TMPDIR";
        var prior = Environment.GetEnvironmentVariable(variable);
        var temp = _tempDir.Directory("tmp");
        string path;
        Environment.SetEnvironmentVariable(variable, temp);
        try { path = BeagleTrace.DefaultFilePath(12345, new DateTime(2026, 4, 23, 0, 0, 0, DateTimeKind.Utc)); }
        finally { Environment.SetEnvironmentVariable(variable, prior); }
        var name = Path.GetFileName(path);
        Assert.Equal("beagle-trace-12345-20260423.jsonl", name);
        Assert.Equal(temp.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetDirectoryName(path)!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }
}

[CollectionDefinition("BeagleTrace", DisableParallelization = true)]
public sealed class BeagleTraceCollection { }
