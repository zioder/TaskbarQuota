using TaskbarQuota.Usage;

namespace TaskbarQuota;

internal enum MainWindowPage
{
    Cost,
    Dashboard,
    Settings,
}

internal readonly record struct MainWindowNavigationTarget(
    MainWindowPage Page,
    ProviderId? ProviderId = null)
{
    internal static readonly MainWindowNavigationTarget Cost = new(MainWindowPage.Cost);
    internal static readonly MainWindowNavigationTarget Settings = new(MainWindowPage.Settings);

    internal static MainWindowNavigationTarget Dashboard(ProviderId? providerId = null)
        => new(MainWindowPage.Dashboard, providerId);
}

internal sealed class MainWindowNavigationState
{
    private MainWindowNavigationTarget _lastTarget;

    public MainWindowNavigationState(MainWindowNavigationTarget? initialTarget = null)
    {
        _lastTarget = initialTarget is { } target
            ? NormalizeTarget(target)
            : MainWindowNavigationTarget.Cost;
    }

    public MainWindowNavigationTarget LastTarget => _lastTarget;
    public bool IsHidden { get; private set; }
    public bool IsContentUnloaded { get; private set; }

    public void RecordNavigation(MainWindowPage page, ProviderId? providerId = null)
    {
        _lastTarget = NormalizeTarget(new MainWindowNavigationTarget(page, providerId));
        IsContentUnloaded = false;
    }

    public void RecordProviderSelection(ProviderId? providerId)
    {
        if (_lastTarget.Page == MainWindowPage.Dashboard)
            _lastTarget = MainWindowNavigationTarget.Dashboard(providerId);
    }

    /// <summary>
    /// Marks the window hidden and reports whether the page visual tree should be unloaded.
    /// Repeated calls while already unloaded return false so hide cleanup stays idempotent.
    /// </summary>
    public bool BeginHide(bool shouldUnloadContent)
    {
        IsHidden = true;
        if (!shouldUnloadContent || IsContentUnloaded)
            return false;

        IsContentUnloaded = true;
        return true;
    }

    /// <summary>
    /// Transitions the window back to visible and returns the target to navigate to, or null when
    /// the visual tree is still loaded and no explicit target was requested.
    /// <see cref="IsContentUnloaded"/> remains true until <see cref="RecordNavigation"/> confirms
    /// navigation succeeded, so a failed restore retries on the next show.
    /// </summary>
    public MainWindowNavigationTarget? BeginShow(MainWindowNavigationTarget? explicitTarget = null)
    {
        IsHidden = false;

        if (explicitTarget is { } requested)
        {
            _lastTarget = NormalizeTarget(requested);
            return _lastTarget;
        }

        return IsContentUnloaded ? _lastTarget : null;
    }

    private static MainWindowNavigationTarget NormalizeTarget(MainWindowNavigationTarget target)
        => target.Page == MainWindowPage.Dashboard
            ? MainWindowNavigationTarget.Dashboard(target.ProviderId)
            : new MainWindowNavigationTarget(target.Page);
}
