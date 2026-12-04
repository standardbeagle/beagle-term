using BeagleTerm.Store;

namespace BeagleTerm.Tests;

/// <summary>
/// A <see cref="SessionStore"/> on a throwaway path, for tests that build something owning a store.
///
/// <para>
/// The parameterless <c>SessionStore()</c> opens the developer's REAL database
/// (<c>~/.config/beagleterm/sessions.db</c>) and runs migrations against it. Two
/// <c>ServiceContainer</c> tests reached it through the container, so every `tman gate` run
/// silently migrated the live database. It was invisible for seven migrations because none of them
/// removed anything — the eighth rebuilt a table, and the installed build could no longer read it.
/// </para>
///
/// <para>
/// Files are left in place rather than tracked and deleted: a test that fails mid-migration is worth
/// being able to inspect while the run lasts. They go under the run's temp root
/// (<see cref="TestTemp.Root"/>), which is removed when the run ends; Windows does not empty its
/// temp directory on its own, and these piled up there by the thousand before.
/// </para>
///
/// <para>
/// The database starts as a copy of one migrated once per test process (<see cref="Migrated"/>):
/// running every migration from empty, a transaction and commit each, measured ~75 ms per store
/// against ~10 ms for copy-and-open, and hundreds of gate tests open one. The copy is still opened
/// by the real constructor (PRAGMAs, the forward-version guard, the no-op migration pass); what it
/// skips is re-proving the migrations, which is the job of the tests that construct a store from
/// an empty or older file themselves (<c>SessionStoreTests</c>, <c>SessionStoreSchemaV*Tests</c>,
/// <c>SessionStoreForwardVersionTests</c>) — those must not use this.
/// </para>
/// </summary>
internal static class TempStore
{
    public static SessionStore Create() => new(Migrated(NewPath()));

    /// <summary>
    /// Puts a database already migrated to the latest schema at <paramref name="dbPath"/> (creating
    /// its directory) and returns the path, for a test that opens <c>new SessionStore(path)</c>
    /// itself.
    /// </summary>
    public static string Migrated(string dbPath)
    {
        var template = Template.Value;
        var dir = Path.GetDirectoryName(dbPath);
        if (dir is not null) Directory.CreateDirectory(dir);
        File.Copy(template, dbPath);
        // Closing the template's only connection checkpoints and removes its WAL; should a build
        // ever leave one behind, the copy is only consistent with it.
        if (File.Exists(template + "-wal"))
            File.Copy(template + "-wal", dbPath + "-wal");
        return dbPath;
    }

    private static readonly Lazy<string> Template = new(() =>
    {
        var path = NewPath();
        new SessionStore(path).Dispose();
        return path;
    });

    private static string NewPath() => TestTemp.NewPath("beagle-test-", ".db");
}
