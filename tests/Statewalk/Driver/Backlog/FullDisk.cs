using Microsoft.Data.Sqlite;

namespace BeagleTerm.Statewalk;

/// <summary>A backlog.db on a full disk: a write of an item, and a first one of a setting, fails and reading goes on, until there is room again.</summary>
static class FullDisk
{
    private static readonly (string Name, string On)[] Triggers =
        [("full_i", "INSERT ON items"), ("full_u", "UPDATE ON items"), ("full_d", "DELETE ON items"), ("full_m", "INSERT ON meta")];

    public static void Begin(string db) =>
        Run(db, string.Concat(Triggers.Select(t => $"CREATE TRIGGER {t.Name} BEFORE {t.On} BEGIN SELECT RAISE(ABORT, 'no'); END;")));

    public static void End(string db) => Run(db, string.Concat(Triggers.Select(t => $"DROP TRIGGER {t.Name};")));

    private static void Run(string path, string sql)
    {
        using var db = new SqliteConnection($"Data Source={path};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
