using BeagleTerm.App.Handlers;
using BeagleTerm.Tests.Fixtures;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <see cref="UiPreferencesHandler.ResetForE2eIfAsked"/>: the E2E backend starts from no UI
/// preferences (a failed collapse test left <c>sidebar.collapsed=true</c> in a box's e2e instance and
/// failed every later run there), and a user's default instance is never cleared, whatever the
/// variable says. The flag and the instance are passed in, so no environment variable is set here.
/// </summary>
public class UiPreferencesE2eResetTests : IDisposable
{
    private readonly SessionStoreFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public void Asked_on_a_named_instance_every_preference_row_goes()
    {
        var store = _fixture.OpenStore();
        store.SetUiPreference("sidebar.collapsed", "true");
        store.SetUiPreference("dock.hidden", "true");

        var removed = UiPreferencesHandler.ResetForE2eIfAsked(store, "1", isDefaultInstance: false);

        Assert.Equal(2, removed);
        Assert.Empty(store.GetAllUiPreferences());
        Assert.Null(store.GetUiPreference("sidebar.collapsed"));
    }

    [Fact]
    public void The_default_instance_is_never_cleared()
    {
        var store = _fixture.OpenStore();
        store.SetUiPreference("sidebar.collapsed", "true");

        var removed = UiPreferencesHandler.ResetForE2eIfAsked(store, "1", isDefaultInstance: true);

        Assert.Equal(0, removed);
        Assert.Equal("true", store.GetUiPreference("sidebar.collapsed"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("true")]
    public void Without_the_flag_nothing_is_cleared(string? flag)
    {
        var store = _fixture.OpenStore();
        store.SetUiPreference("sidebar.collapsed", "true");

        Assert.Equal(0, UiPreferencesHandler.ResetForE2eIfAsked(store, flag, isDefaultInstance: false));
        Assert.Equal("true", store.GetUiPreference("sidebar.collapsed"));
    }
}
