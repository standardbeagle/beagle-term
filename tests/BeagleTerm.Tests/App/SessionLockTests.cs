using System.Runtime.InteropServices;
using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

public sealed class SessionLockTests
{
    [Theory]
    [InlineData(7, true)]
    [InlineData(8, false)]
    [InlineData(5, null)] // a logon
    [InlineData(3, null)] // a remote connect
    public void OnlyALockAndAnUnlockSaySomething(int what, bool? locked) =>
        Assert.Equal(locked, SessionLock.Change(what));

    [Theory]
    [InlineData(1, 0, true)]
    [InlineData(1, 1, false)]
    [InlineData(1, -1, null)] // Windows does not know
    [InlineData(2, 0, null)]  // a layout this does not read
    public void TheSessionsFlagsSayWhetherItIsLocked(int level, int flags, bool? locked)
    {
        var buffer = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.WriteInt32(buffer, 0, level);
            Marshal.WriteInt32(buffer, 4, 0);
            Marshal.WriteInt32(buffer, 8, 3);  // the session's id
            Marshal.WriteInt32(buffer, 12, 0); // connected
            Marshal.WriteInt32(buffer, 16, flags);
            Assert.Equal(locked, SessionLock.Decode(buffer, 24));
            Assert.Null(SessionLock.Decode(buffer, 16));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>The call itself, on the machine's own session. What it answers depends on who is there, so only that it returns is held.</summary>
    [Fact]
    public void ReadingItDoesNotThrowOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        _ = SessionLock.Read();
    }
}
