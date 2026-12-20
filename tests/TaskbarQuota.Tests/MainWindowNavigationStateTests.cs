using TaskbarQuota.Usage;

namespace TaskbarQuota.Tests;

public class MainWindowNavigationStateTests
{
    [Fact]
    public void DefaultsToCostAndVisibleLoadedState()
    {
        var state = new MainWindowNavigationState();

        Assert.Equal(MainWindowNavigationTarget.Cost, state.LastTarget);
        Assert.False(state.IsHidden);
        Assert.False(state.IsContentUnloaded);
    }

    [Fact]
    public void HideThenShowRestoresLastDashboardProvider()
    {
        var state = new MainWindowNavigationState();
        state.RecordNavigation(MainWindowPage.Dashboard, ProviderId.Claude);

        Assert.True(state.BeginHide(shouldUnloadContent: true));
        Assert.True(state.IsHidden);
        Assert.True(state.IsContentUnloaded);

        var target = state.BeginShow();

        Assert.False(state.IsHidden);
        Assert.Equal(MainWindowNavigationTarget.Dashboard(ProviderId.Claude), target);
        // Remains unloaded until navigation confirms success.
        Assert.True(state.IsContentUnloaded);

        state.RecordNavigation(target!.Value.Page, target.Value.ProviderId);
        Assert.False(state.IsContentUnloaded);
    }

    [Fact]
    public void HideThenShowRestoresSettingsAndCostPages()
    {
        var state = new MainWindowNavigationState();
        state.RecordNavigation(MainWindowPage.Settings);

        Assert.True(state.BeginHide(shouldUnloadContent: true));
        Assert.Equal(MainWindowNavigationTarget.Settings, state.BeginShow());
        state.RecordNavigation(MainWindowPage.Settings);

        state.RecordNavigation(MainWindowPage.Cost);
        Assert.True(state.BeginHide(shouldUnloadContent: true));
        Assert.Equal(MainWindowNavigationTarget.Cost, state.BeginShow());
    }

    [Fact]
    public void ExplicitTargetOverridesRememberedPageOnShow()
    {
        var state = new MainWindowNavigationState();
        state.RecordNavigation(MainWindowPage.Dashboard, ProviderId.Codex);
        Assert.True(state.BeginHide(shouldUnloadContent: true));

        var target = state.BeginShow(MainWindowNavigationTarget.Settings);

        Assert.Equal(MainWindowNavigationTarget.Settings, target);
        Assert.Equal(MainWindowNavigationTarget.Settings, state.LastTarget);
        Assert.False(state.IsHidden);
    }

    [Fact]
    public void RepeatedHideWhileUnloadedIsIdempotent()
    {
        var state = new MainWindowNavigationState();

        Assert.True(state.BeginHide(shouldUnloadContent: true));
        Assert.False(state.BeginHide(shouldUnloadContent: true));
        Assert.True(state.IsHidden);
        Assert.True(state.IsContentUnloaded);
    }

    [Fact]
    public void HideBeforeRootLoadedDoesNotMarkContentUnloaded()
    {
        var state = new MainWindowNavigationState();

        Assert.False(state.BeginHide(shouldUnloadContent: false));
        Assert.True(state.IsHidden);
        Assert.False(state.IsContentUnloaded);
        Assert.Null(state.BeginShow());
    }

    [Fact]
    public void FailedRestoreRetriesSameTargetOnNextShow()
    {
        var state = new MainWindowNavigationState();
        state.RecordNavigation(MainWindowPage.Settings);
        Assert.True(state.BeginHide(shouldUnloadContent: true));

        var firstAttempt = state.BeginShow();
        Assert.Equal(MainWindowNavigationTarget.Settings, firstAttempt);
        // Simulate Navigate throwing before RecordNavigation runs.
        Assert.True(state.IsContentUnloaded);

        var secondAttempt = state.BeginShow();
        Assert.Equal(MainWindowNavigationTarget.Settings, secondAttempt);
    }

    [Fact]
    public void ShowWhileAlreadyLoadedWithoutExplicitTargetDoesNotNavigate()
    {
        var state = new MainWindowNavigationState();
        state.RecordNavigation(MainWindowPage.Dashboard, ProviderId.Cursor);

        Assert.Null(state.BeginShow());
        Assert.False(state.IsHidden);
    }

    [Fact]
    public void NonDashboardPagesDiscardProviderId()
    {
        var state = new MainWindowNavigationState(new MainWindowNavigationTarget(MainWindowPage.Settings, ProviderId.Claude));
        Assert.Null(state.LastTarget.ProviderId);

        state.RecordNavigation(MainWindowPage.Cost, ProviderId.Codex);
        Assert.Null(state.LastTarget.ProviderId);
    }

    [Fact]
    public void RecordProviderSelectionUpdatesOnlyDashboardTarget()
    {
        var state = new MainWindowNavigationState();
        state.RecordProviderSelection(ProviderId.Claude);
        Assert.Equal(MainWindowNavigationTarget.Cost, state.LastTarget);

        state.RecordNavigation(MainWindowPage.Dashboard, ProviderId.Claude);
        state.RecordProviderSelection(ProviderId.Codex);
        Assert.Equal(MainWindowNavigationTarget.Dashboard(ProviderId.Codex), state.LastTarget);
    }
}
