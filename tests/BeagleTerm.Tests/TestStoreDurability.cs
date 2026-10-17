using System.Runtime.CompilerServices;
using BeagleTerm.Store;

namespace BeagleTerm.Tests;

/// <summary>
/// Opens every test <see cref="SessionStore"/> with <c>PRAGMA synchronous = NORMAL</c>: in WAL mode
/// a commit no longer waits for an fsync. That is durability against power loss, which no test
/// observes; what tests do observe — statement results, visibility to a second connection,
/// rollback, the schema — is unchanged. See <see cref="SessionStore.SynchronousForTests"/>.
/// A module initializer runs once, before any test.
/// </summary>
internal static class TestStoreDurability
{
    [ModuleInitializer]
    internal static void Relax() => SessionStore.SynchronousForTests = "NORMAL";
}
