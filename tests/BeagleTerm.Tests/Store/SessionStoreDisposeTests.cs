using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// Every store call holds <c>_connectionLock</c> for the life of its command; <c>Dispose</c> did
/// not, so a shutdown racing a layout persist closed the connection underneath an open
/// transaction and the commit threw on a dead connection.
/// </summary>
public sealed class SessionStoreDisposeTests
{
    [Fact]
    public async Task Dispose_WaitsForATransactionInFlight()
    {
        var store = TempStore.Create();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        var transaction = Task.Run(() => store.InTransaction(() =>
        {
            entered.Set();
            release.Wait(TestTimeouts.Hang);
            store.SetUiPreference("probe", "written");
        }));
        Assert.True(entered.Wait(TestTimeouts.Hang));

        var dispose = Task.Run(store.Dispose);
        // Not a timing claim: whatever the scheduler does, Dispose may not finish while the
        // transaction holds the connection. A slow machine only makes this weaker, never red.
        Assert.False(dispose.Wait(TimeSpan.FromMilliseconds(200)));

        release.Set();
        await transaction.WaitAsync(TestTimeouts.Hang);
        await dispose.WaitAsync(TestTimeouts.Hang);
    }
}
