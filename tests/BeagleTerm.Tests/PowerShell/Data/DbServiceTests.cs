using Xunit;
using BeagleTerm.PowerShell.Data;

namespace BeagleTerm.Tests.PowerShell.Data;

[Trait("Category", "Data")]
public class DbServiceTests : IDisposable
{
    private readonly DbService _sut = new();

    public void Dispose()
    {
        _sut.Dispose();
    }

    /// <summary>
    /// Creates a fresh in-memory SQLite database with a test users table.
    /// </summary>
    private async Task<string> CreateTestDatabase(string name = "test")
    {
        var config = new DbConnectionConfig
        {
            Provider = DbProvider.SQLite,
            ConnectionString = "Data Source=:memory:",
        };
        await _sut.CreateConnectionAsync(name, config);

        await _sut.ExecuteNonQueryAsync(name, @"
            CREATE TABLE users (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                email TEXT,
                age INTEGER
            )");

        await _sut.ExecuteNonQueryAsync(name, @"
            INSERT INTO users (name, email, age) VALUES
            ('Alice', 'alice@example.com', 30),
            ('Bob', 'bob@example.com', 25),
            ('Charlie', NULL, 35)
        ");

        return name;
    }

    // ---- Connection Management ----

    [Fact]
    public async Task CreateConnectionAsync_SQLite_Succeeds()
    {
        var config = new DbConnectionConfig
        {
            Provider = DbProvider.SQLite,
            ConnectionString = "Data Source=:memory:",
        };

        var session = await _sut.CreateConnectionAsync("sqlite-test", config);

        Assert.NotNull(session);
        Assert.Equal("sqlite-test", session.Name);
        Assert.True(session.IsConnected);
        Assert.NotNull(session.ServerVersion);
    }

    [Fact]
    public async Task CreateConnectionAsync_DuplicateName_OverwritesConnection()
    {
        var config = new DbConnectionConfig
        {
            Provider = DbProvider.SQLite,
            ConnectionString = "Data Source=:memory:",
        };

        var first = await _sut.CreateConnectionAsync("dup", config);
        var second = await _sut.CreateConnectionAsync("dup", config);

        Assert.NotNull(second);
        Assert.Equal("dup", second.Name);
        // Only one session should exist with this name
        var all = _sut.GetAllConnections();
        Assert.Single(all, s => s.Name == "dup");
    }

    [Fact]
    public void GetConnection_ReturnsNull_WhenNotFound()
    {
        var session = _sut.GetConnection("nonexistent");

        Assert.Null(session);
    }

    [Fact]
    public async Task GetAllConnections_ReturnsAll()
    {
        var config = new DbConnectionConfig
        {
            Provider = DbProvider.SQLite,
            ConnectionString = "Data Source=:memory:",
        };

        await _sut.CreateConnectionAsync("one", config);
        await _sut.CreateConnectionAsync("two", config);

        var all = _sut.GetAllConnections();

        Assert.Equal(2, all.Count);
        Assert.Contains(all, s => s.Name == "one");
        Assert.Contains(all, s => s.Name == "two");
    }

    [Fact]
    public async Task RemoveConnection_Removes()
    {
        var config = new DbConnectionConfig
        {
            Provider = DbProvider.SQLite,
            ConnectionString = "Data Source=:memory:",
        };
        await _sut.CreateConnectionAsync("to-remove", config);

        _sut.RemoveConnection("to-remove");

        Assert.Null(_sut.GetConnection("to-remove"));
    }

    [Fact]
    public async Task SetActiveConnection_SetsActive()
    {
        var config = new DbConnectionConfig
        {
            Provider = DbProvider.SQLite,
            ConnectionString = "Data Source=:memory:",
        };
        await _sut.CreateConnectionAsync("active-test", config);

        var result = _sut.SetActiveConnection("active-test");

        Assert.True(result);
    }

    [Fact]
    public async Task GetActiveConnection_ReturnsActive()
    {
        var config = new DbConnectionConfig
        {
            Provider = DbProvider.SQLite,
            ConnectionString = "Data Source=:memory:",
        };
        await _sut.CreateConnectionAsync("active", config);
        _sut.SetActiveConnection("active");

        var active = _sut.GetActiveConnection();

        Assert.Equal("active", active);
    }

    [Fact]
    public async Task CreateConnectionAsync_UnsupportedProvider_Throws()
    {
        var config = new DbConnectionConfig
        {
            Provider = DbProvider.SqlServer,
            ConnectionString = "Server=localhost;Database=test;",
        };

        await Assert.ThrowsAsync<NotSupportedException>(
            () => _sut.CreateConnectionAsync("sqlserver", config));
    }

    [Fact]
    public async Task CreateConnectionAsync_UnsupportedProvider_PostgreSQL_Throws()
    {
        var config = new DbConnectionConfig
        {
            Provider = DbProvider.PostgreSQL,
            ConnectionString = "Host=localhost;Database=test;",
        };

        await Assert.ThrowsAsync<NotSupportedException>(
            () => _sut.CreateConnectionAsync("pg", config));
    }

    [Fact]
    public async Task CreateConnectionAsync_UnsupportedProvider_MySQL_Throws()
    {
        var config = new DbConnectionConfig
        {
            Provider = DbProvider.MySQL,
            ConnectionString = "Server=localhost;Database=test;",
        };

        await Assert.ThrowsAsync<NotSupportedException>(
            () => _sut.CreateConnectionAsync("mysql", config));
    }

    // ---- Query Execution ----

    [Fact]
    public async Task ExecuteQueryAsync_SelectAll_ReturnsRows()
    {
        await CreateTestDatabase();

        var result = await _sut.ExecuteQueryAsync("test", "SELECT * FROM users");

        Assert.Null(result.Error);
        Assert.Equal(3, result.RowCount);
        Assert.Equal(4, result.Columns.Count);
        Assert.Contains(result.Columns, c => c.Name == "id");
        Assert.Contains(result.Columns, c => c.Name == "name");
        Assert.Contains(result.Columns, c => c.Name == "email");
        Assert.Contains(result.Columns, c => c.Name == "age");
    }

    [Fact]
    public async Task ExecuteQueryAsync_WithParameters_ParameterizedCorrectly()
    {
        await CreateTestDatabase();

        var parameters = new Dictionary<string, object?> { ["name"] = "Alice" };
        var result = await _sut.ExecuteQueryAsync("test", "SELECT * FROM users WHERE name = @name", parameters);

        Assert.Null(result.Error);
        Assert.Equal(1, result.RowCount);
        Assert.Equal("Alice", result.Rows[0]["name"]);
    }

    [Fact]
    public async Task ExecuteQueryAsync_InvalidSql_ReturnsError()
    {
        await CreateTestDatabase();

        var result = await _sut.ExecuteQueryAsync("test", "SELECT * FROM nonexistent_table");

        Assert.NotNull(result.Error);
        Assert.Empty(result.Rows);
    }

    [Fact]
    public async Task ExecuteQueryAsync_CapturesExecutionTime()
    {
        await CreateTestDatabase();

        var result = await _sut.ExecuteQueryAsync("test", "SELECT * FROM users");

        Assert.True(result.ExecutionTime > TimeSpan.Zero);
    }

    [Fact]
    public async Task ExecuteNonQueryAsync_Insert_ReturnsAffectedRows()
    {
        await CreateTestDatabase();

        var result = await _sut.ExecuteNonQueryAsync("test",
            "INSERT INTO users (name, email, age) VALUES ('Dave', 'dave@example.com', 40)");

        Assert.Null(result.Error);
        Assert.True(result.IsNonQuery);
        Assert.Equal(1, result.AffectedRows);
    }

    [Fact]
    public async Task ExecuteNonQueryAsync_Update_ReturnsAffectedRows()
    {
        await CreateTestDatabase();

        var result = await _sut.ExecuteNonQueryAsync("test",
            "UPDATE users SET age = 99 WHERE name = 'Alice'");

        Assert.Null(result.Error);
        Assert.True(result.IsNonQuery);
        Assert.Equal(1, result.AffectedRows);
    }

    [Fact]
    public async Task ExecuteNonQueryAsync_CreateTable_Succeeds()
    {
        await CreateTestDatabase();

        var result = await _sut.ExecuteNonQueryAsync("test",
            "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT)");

        Assert.Null(result.Error);
        Assert.True(result.IsNonQuery);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ConnectionNotFound_ReturnsError()
    {
        var result = await _sut.ExecuteQueryAsync("missing", "SELECT 1");

        Assert.NotNull(result.Error);
        Assert.Contains("not found", result.Error);
    }

    [Fact]
    public async Task ExecuteNonQueryAsync_ConnectionNotFound_ReturnsError()
    {
        var result = await _sut.ExecuteNonQueryAsync("missing", "INSERT INTO x VALUES (1)");

        Assert.NotNull(result.Error);
        Assert.Contains("not found", result.Error);
        Assert.True(result.IsNonQuery);
    }

    // ---- Schema ----

    [Fact]
    public async Task GetTablesAsync_ReturnsTableList()
    {
        await CreateTestDatabase();

        var tables = await _sut.GetTablesAsync("test");

        Assert.NotEmpty(tables);
        Assert.Contains(tables, t => t.Name == "users");
    }

    [Fact]
    public async Task GetTablesAsync_IncludesViews()
    {
        await CreateTestDatabase();
        await _sut.ExecuteNonQueryAsync("test",
            "CREATE VIEW active_users AS SELECT * FROM users WHERE age > 20");

        var tables = await _sut.GetTablesAsync("test");

        var view = tables.FirstOrDefault(t => t.Name == "active_users");
        Assert.NotNull(view);
        Assert.Equal("VIEW", view.TableType);
    }

    [Fact]
    public async Task GetTableDetailAsync_ReturnsColumns()
    {
        await CreateTestDatabase();

        var detail = await _sut.GetTableDetailAsync("test", "users");

        Assert.NotNull(detail);
        Assert.Equal("users", detail.Name);
        Assert.Equal(4, detail.Columns.Count);
        Assert.Contains(detail.Columns, c => c.Name == "id");
        Assert.Contains(detail.Columns, c => c.Name == "name");
        Assert.Contains(detail.Columns, c => c.Name == "email");
        Assert.Contains(detail.Columns, c => c.Name == "age");
    }

    [Fact]
    public async Task GetTableDetailAsync_IncludesIndexes()
    {
        await CreateTestDatabase();
        await _sut.ExecuteNonQueryAsync("test",
            "CREATE INDEX idx_users_name ON users (name)");

        var indexes = await _sut.GetIndexesAsync("test", "users");

        Assert.NotEmpty(indexes);
        Assert.Contains(indexes, i => i.Name == "idx_users_name");
    }

    [Fact]
    public async Task GetTableDetailAsync_IncludesForeignKeys()
    {
        await CreateTestDatabase();
        await _sut.ExecuteNonQueryAsync("test", @"
            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                user_id INTEGER REFERENCES users(id),
                total REAL
            )");

        var fks = await _sut.GetForeignKeysAsync("test", "orders");

        Assert.NotEmpty(fks);
        Assert.Contains(fks, fk => fk.ReferencedTable == "users" && fk.ReferencedColumn == "id");
    }

    [Fact]
    public async Task GetTableDetailAsync_DetectsAutoIncrement()
    {
        await CreateTestDatabase();

        var detail = await _sut.GetTableDetailAsync("test", "users");

        Assert.NotNull(detail);
        var idCol = detail.Columns.FirstOrDefault(c => c.Name == "id");
        Assert.NotNull(idCol);
        Assert.True(idCol.IsAutoIncrement);
    }

    [Fact]
    public async Task GetTableDetailAsync_DetectsNullability()
    {
        await CreateTestDatabase();

        var detail = await _sut.GetTableDetailAsync("test", "users");

        Assert.NotNull(detail);
        var nameCol = detail.Columns.First(c => c.Name == "name");
        Assert.False(nameCol.IsNullable); // TEXT NOT NULL

        var emailCol = detail.Columns.First(c => c.Name == "email");
        Assert.True(emailCol.IsNullable); // TEXT (nullable by default)
    }

    [Fact]
    public async Task GetTableDetailAsync_UnknownTable_ReturnsNull()
    {
        await CreateTestDatabase();

        var detail = await _sut.GetTableDetailAsync("test", "nonexistent_table");

        Assert.Null(detail);
    }

    // ---- Edge Cases ----

    [Fact]
    public async Task RemoveConnection_ClearsActiveSession()
    {
        var config = new DbConnectionConfig
        {
            Provider = DbProvider.SQLite,
            ConnectionString = "Data Source=:memory:",
        };
        await _sut.CreateConnectionAsync("to-clear", config);
        _sut.SetActiveConnection("to-clear");

        _sut.RemoveConnection("to-clear");

        Assert.Null(_sut.GetActiveConnection());
    }

    [Fact]
    public void SetActiveConnection_ReturnsFalse_WhenNotFound()
    {
        var result = _sut.SetActiveConnection("nonexistent");

        Assert.False(result);
    }

    [Fact]
    public async Task ExecuteQueryAsync_NullValues_HandledCorrectly()
    {
        await CreateTestDatabase();

        var result = await _sut.ExecuteQueryAsync("test",
            "SELECT * FROM users WHERE email IS NULL");

        Assert.Null(result.Error);
        Assert.Equal(1, result.RowCount);
        Assert.Null(result.Rows[0]["email"]);
    }

    [Fact]
    public async Task GetTablesAsync_ConnectionNotFound_ReturnsEmpty()
    {
        var tables = await _sut.GetTablesAsync("missing");

        Assert.Empty(tables);
    }

    [Fact]
    public async Task GetTableDetailAsync_ConnectionNotFound_ReturnsNull()
    {
        var detail = await _sut.GetTableDetailAsync("missing", "users");

        Assert.Null(detail);
    }

    [Fact]
    public async Task GetIndexesAsync_ConnectionNotFound_ReturnsEmpty()
    {
        var indexes = await _sut.GetIndexesAsync("missing", "users");

        Assert.Empty(indexes);
    }

    [Fact]
    public async Task GetForeignKeysAsync_ConnectionNotFound_ReturnsEmpty()
    {
        var fks = await _sut.GetForeignKeysAsync("missing", "users");

        Assert.Empty(fks);
    }
}
