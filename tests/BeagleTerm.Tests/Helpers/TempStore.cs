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
/// Files are left in the temp directory rather than tracked and deleted: a test that fails
/// mid-migration is worth being able to inspect, and the OS reclaims them. That trade is only
/// acceptable because the path is disposable — which is the entire point of this helper.
/// </para>
/// </summary>
internal static class TempStore
{
    public static SessionStore Create() => new(Path.Combine(
        Path.GetTempPath(), $"beagle-test-{Guid.NewGuid():N}.db"));
}
