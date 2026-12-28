using BeagleTerm.App;
using BeagleTerm.App.RemoteAccess;
using Microsoft.Win32;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>Start at sign-in: one value in the user's own Run key, and what Windows does with it is said.</summary>
public class SignInStartTests
{
    private const string Program = @"C:\Users\Jo Doe\AppData\Local\BeagleTerm\current\BeagleTerm.exe";

    [Fact]
    public void TheWebHostsEntries_AreNotTakenForTheApps() => Assert.False(WebAutostart.IsOurs(SignInStart.ValueName));

    [Fact]
    public void AFolderWithASpace_IsQuoted() => Assert.Equal($"\"{Program}\" --at-sign-in", SignInStart.CommandFor(Program));

    [SkippableFact]
    public void OnAndOff_AreOneValue_AndAnothersEntryStays() => WithKey((root, start) =>
    {
        using var run = Registry.CurrentUser.CreateSubKey($@"{root}\Run");
        run.SetValue("OneDrive", "other");
        Assert.False(start.Read(Program).On);
        Assert.Equal(new SignInStart.Status(true, true, null), start.Set(Program, on: true));
        Assert.Equal($"\"{Program}\" --at-sign-in", run.GetValue(SignInStart.ValueName));
        Assert.False(start.Read(@"D:\portable\BeagleTerm.exe").On); // another copy is not the one that starts
        Assert.False(start.Set(Program, on: false).On);
        start.Set(Program, on: true);
        start.Remove();
        Assert.Equal(["OneDrive"], run.GetValueNames());
    });

    [SkippableFact]
    public void TurnedOffInWindowsOwnList_IsSaid_AndLeftAsItIs() => WithKey((root, start) =>
    {
        using var approved = Registry.CurrentUser.CreateSubKey($@"{root}\Explorer\StartupApproved\Run");
        byte[] off = [3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8];
        approved.SetValue(SignInStart.ValueName, off);
        Assert.Contains("Apps > Startup", start.Set(Program, on: true).HeldBack);
        Assert.Equal(off, approved.GetValue(SignInStart.ValueName));
        approved.SetValue(SignInStart.ValueName, new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        Assert.Null(start.Read(Program).HeldBack);
    });

    [SkippableFact]
    public void ACompanyPolicy_IsNamed() => WithKey((root, start) =>
    {
        using var policy = Registry.CurrentUser.CreateSubKey($@"{root}\Policies\Explorer");
        policy.SetValue("DisableCurrentUserRun", 1, RegistryValueKind.DWord);
        Assert.Contains("Group Policy", start.Set(Program, on: true).HeldBack);
        Assert.Null(start.Set(Program, on: false).HeldBack);
    });

    /// <summary>A scratch key of its own: the user's real Run key is never touched.</summary>
    private static void WithKey(Action<string, SignInStart> act)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the Windows registry");
        var root = $@"Software\BeagleTermTests\{Guid.NewGuid():N}";
        try { act(root, new SignInStart(root)); }
        finally { Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false); }
    }
}
