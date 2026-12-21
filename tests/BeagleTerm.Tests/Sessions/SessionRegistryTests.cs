using Xunit;
using BeagleTerm.Sessions;

namespace BeagleTerm.Tests.Sessions;

#pragma warning disable CS0618 // Tests for the obsolete KDL registry (retained for migration coverage)
public class SessionRegistryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _filePath;
    private readonly SessionRegistry _registry;

    public SessionRegistryTests()
    {
        _tempDir = Path.Combine(TestTemp.Root, $"beagleterm-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _filePath = Path.Combine(_tempDir, "sessions.kdl");
        _registry = new SessionRegistry(_filePath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void Load_MissingFile_ReturnsEmptyList()
    {
        var sessions = _registry.Load();
        Assert.Empty(sessions);
    }

    [Fact]
    public void SaveAndLoad_RoundTrips()
    {
        var created = new DateTime(2026, 2, 11, 15, 0, 0, DateTimeKind.Utc);
        var attached = new DateTime(2026, 2, 11, 16, 30, 0, DateTimeKind.Utc);

        var sessions = new List<SessionInfo>
        {
            new()
            {
                Id = "abc123",
                Name = "dev-server",
                Command = "/bin/bash",
                Cwd = "/home/user/project",
                Host = "local",
                Pid = 12345,
                State = SessionState.Detached,
                Created = created,
                LastAttached = attached
            }
        };

        _registry.Save(sessions);
        var loaded = _registry.Load();

        Assert.Single(loaded);
        var s = loaded[0];
        Assert.Equal("abc123", s.Id);
        Assert.Equal("dev-server", s.Name);
        Assert.Equal("/bin/bash", s.Command);
        Assert.Equal("/home/user/project", s.Cwd);
        Assert.Equal("local", s.Host);
        Assert.Equal(12345, s.Pid);
        Assert.Equal(SessionState.Detached, s.State);
        Assert.Equal(created, s.Created);
        Assert.Equal(attached, s.LastAttached);
    }

    [Fact]
    public void SaveAndLoad_MultipleSessions()
    {
        var sessions = new List<SessionInfo>
        {
            new() { Id = "s1", Name = "first", Command = "/bin/bash", Cwd = "/work" },
            new() { Id = "s2", Name = "second", Command = "/bin/zsh", Cwd = "/home" },
            new() { Id = "s3", Name = "third", Command = "cmd.exe", Cwd = "C:\\" }
        };

        _registry.Save(sessions);
        var loaded = _registry.Load();

        Assert.Equal(3, loaded.Count);
        Assert.Equal("s1", loaded[0].Id);
        Assert.Equal("s2", loaded[1].Id);
        Assert.Equal("s3", loaded[2].Id);
    }

    [Fact]
    public void SaveAndLoad_EmptyList()
    {
        _registry.Save([]);
        var loaded = _registry.Load();
        Assert.Empty(loaded);
    }

    [Fact]
    public void Save_CreatesDirectoryIfMissing()
    {
        var nestedDir = Path.Combine(_tempDir, "nested", "deep");
        var nestedPath = Path.Combine(nestedDir, "sessions.kdl");
        var registry = new SessionRegistry(nestedPath);

        registry.Save([new SessionInfo { Id = "x", Name = "test", Command = "/bin/sh", Cwd = "/" }]);

        Assert.True(File.Exists(nestedPath));
    }

    [Fact]
    public void Save_AtomicWrite_NoTempFileRemains()
    {
        _registry.Save([new SessionInfo { Id = "x", Name = "test", Command = "/bin/sh", Cwd = "/" }]);

        Assert.True(File.Exists(_filePath));
        Assert.False(File.Exists(_filePath + ".tmp"));
    }

    [Fact]
    public void Parse_AllSessionStates()
    {
        var kdl = """
            sessions {
              session "r" {
                id "1"
                state "running"
              }
              session "d" {
                id "2"
                state "detached"
              }
              session "e" {
                id "3"
                state "exited"
              }
              session "u" {
                id "4"
                state "unreachable"
              }
            }
            """;

        var sessions = SessionRegistry.Parse(kdl);

        Assert.Equal(4, sessions.Count);
        Assert.Equal(SessionState.Running, sessions[0].State);
        Assert.Equal(SessionState.Detached, sessions[1].State);
        Assert.Equal(SessionState.Exited, sessions[2].State);
        Assert.Equal(SessionState.Unreachable, sessions[3].State);
    }

    [Fact]
    public void Parse_UnknownState_DefaultsToDetached()
    {
        var kdl = """
            sessions {
              session "x" {
                id "1"
                state "banana"
              }
            }
            """;

        var sessions = SessionRegistry.Parse(kdl);

        Assert.Single(sessions);
        Assert.Equal(SessionState.Detached, sessions[0].State);
    }

    [Fact]
    public void Parse_MissingId_SkipsSession()
    {
        var kdl = """
            sessions {
              session "no-id" {
                command "/bin/bash"
              }
            }
            """;

        var sessions = SessionRegistry.Parse(kdl);
        Assert.Empty(sessions);
    }

    [Fact]
    public void Parse_EmptyContent_ReturnsEmptyList()
    {
        var sessions = SessionRegistry.Parse("");
        Assert.Empty(sessions);
    }

    [Fact]
    public void Parse_NoSessionsBlock_ReturnsEmptyList()
    {
        var sessions = SessionRegistry.Parse("other-block { }");
        Assert.Empty(sessions);
    }

    [Fact]
    public void SaveAndLoad_SpecialCharactersInName()
    {
        var sessions = new List<SessionInfo>
        {
            new()
            {
                Id = "special",
                Name = "my \"quoted\" session",
                Command = "/bin/bash",
                Cwd = "/path/with spaces"
            }
        };

        _registry.Save(sessions);
        var loaded = _registry.Load();

        Assert.Single(loaded);
        Assert.Equal("my \"quoted\" session", loaded[0].Name);
        Assert.Equal("/path/with spaces", loaded[0].Cwd);
    }

    [Fact]
    public void ValidateSessions_DeadPid_MarksExited()
    {
        var sessions = new List<SessionInfo>
        {
            new()
            {
                Id = "dead",
                Name = "gone",
                Command = "/bin/bash",
                Cwd = "/work",
                Pid = 999999999, // Almost certainly not a real PID
                State = SessionState.Running
            }
        };

        _registry.ValidateSessions(sessions);

        Assert.Equal(SessionState.Exited, sessions[0].State);
    }

    [Fact]
    public void ValidateSessions_AlreadyExited_NoChange()
    {
        var sessions = new List<SessionInfo>
        {
            new()
            {
                Id = "exited",
                Name = "done",
                Command = "/bin/bash",
                Cwd = "/work",
                Pid = 999999999,
                State = SessionState.Exited
            }
        };

        _registry.ValidateSessions(sessions);

        Assert.Equal(SessionState.Exited, sessions[0].State);
    }

    [Fact]
    public void ValidateSessions_NegativePid_MarksExited()
    {
        var sessions = new List<SessionInfo>
        {
            new()
            {
                Id = "no-pid",
                Name = "test",
                Command = "/bin/bash",
                Cwd = "/work",
                Pid = -1,
                State = SessionState.Detached
            }
        };

        _registry.ValidateSessions(sessions);

        Assert.Equal(SessionState.Exited, sessions[0].State);
    }

    [Fact]
    public void ValidateSessions_LiveProcess_StaysRunning()
    {
        // Use our own PID - guaranteed alive
        var myPid = Environment.ProcessId;

        var sessions = new List<SessionInfo>
        {
            new()
            {
                Id = "alive",
                Name = "self",
                Command = "/bin/bash",
                Cwd = "/work",
                Pid = myPid,
                State = SessionState.Running
            }
        };

        _registry.ValidateSessions(sessions);

        Assert.Equal(SessionState.Running, sessions[0].State);
    }

    [Fact]
    public void Save_OverwritesExistingFile()
    {
        _registry.Save([new SessionInfo { Id = "old", Name = "old", Command = "/bin/sh", Cwd = "/" }]);
        _registry.Save([new SessionInfo { Id = "new", Name = "new", Command = "/bin/bash", Cwd = "/home" }]);

        var loaded = _registry.Load();

        Assert.Single(loaded);
        Assert.Equal("new", loaded[0].Id);
    }
}
