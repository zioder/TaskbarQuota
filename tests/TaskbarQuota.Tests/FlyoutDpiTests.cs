using TaskbarQuota.Taskbar;
using Windows.Graphics;

namespace TaskbarQuota.Tests;

public class FlyoutDpiTests
{
    [Theory]
    [InlineData(96u, 1.0, 96u, false)]
    [InlineData(120u, 1.25, 120u, false)]
    [InlineData(144u, 1.5, 144u, false)]
    [InlineData(144u, 1.5, 96u, true)]
    [InlineData(96u, 1.5, 96u, true)]
    [InlineData(144u, 1.0, 96u, true)]
    [InlineData(144u, null, 96u, true)]
    [InlineData(96u, null, 96u, false)]
    [InlineData(144u, 1.5, 0u, false)]
    public void IsDpiMismatch_DetectsStaleWindowOrXamlScale(
        uint windowDpi,
        double? xamlScale,
        uint expectedDpi,
        bool expectedMismatch)
        => Assert.Equal(
            expectedMismatch,
            WindowDpi.IsDpiMismatch(windowDpi, xamlScale, expectedDpi));

    [Fact]
    public void IsDpiMismatch_ToleratesOneDpiRoundingVariance()
    {
        // 1.255 * 96 = 120.48 -> rounds to 120; 1.26 * 96 = 120.96 -> rounds to 121 (within 1 DPI).
        Assert.False(WindowDpi.IsDpiMismatch(120, 1.26, 120));
        Assert.True(WindowDpi.IsDpiMismatch(120, 1.30, 120));
    }

    [Theory]
    [InlineData(1.5, 144u, 96u, 1.0)]
    [InlineData(1.0, 96u, 144u, 1.5)]
    [InlineData(1.25, 144u, 0u, 1.25)]
    [InlineData(null, 144u, 0u, 1.5)]
    [InlineData(0.0, 120u, 0u, 1.25)]
    [InlineData(null, 0u, 0u, 1.0)]
    public void ResolveScaleForMonitor_PrefersTargetMonitorDpiThenFallbacks(
        double? xamlScale,
        uint windowDpi,
        uint targetMonitorDpi,
        double expectedScale)
        => Assert.Equal(
            expectedScale,
            WindowDpi.ResolveScaleForMonitor(xamlScale, windowDpi, targetMonitorDpi),
            precision: 4);

    [Fact]
    public void ChoosePrewarmRestorePosition_KeepsOnScreenPositionAndFallsBackWhenOffscreen()
    {
        var onScreen = new PointInt32(200, 150);
        var primaryOrigin = new PointInt32(0, 0);

        Assert.Equal(
            onScreen,
            FlyoutWindow.ChoosePrewarmRestorePosition(onScreen, currentPositionOnMonitor: true, primaryOrigin));

        var offScreen = new PointInt32(-32000, -32000);
        Assert.Equal(
            primaryOrigin,
            FlyoutWindow.ChoosePrewarmRestorePosition(offScreen, currentPositionOnMonitor: false, primaryOrigin));
    }

    [Theory]
    // On a 96 DPI monitor with stale 144 DPI / 1.5x scale (laptop 150% -> external 2K 100%).
    [InlineData(true, 96u, 0u, 144u, 1.5, true)]
    // On a 96 DPI monitor with matching 96 DPI / 1.0x scale.
    [InlineData(true, 96u, 0u, 96u, 1.0, false)]
    // On a 144 DPI monitor where the window matches its current monitor (healthy on primary display).
    [InlineData(true, 144u, 96u, 144u, 1.5, false)]
    // Off-screen (e.g. -32000, -32000 or disconnected display) with stale 144 DPI vs 96 DPI fallback.
    [InlineData(false, 0u, 96u, 144u, 1.5, true)]
    // Off-screen but matching fallback DPI.
    [InlineData(false, 0u, 96u, 96u, 1.0, false)]
    public void IsWindowDpiStale_MatchesCurrentMonitorWhenOnScreenOrFallbackWhenOffscreen(
        bool isOnMonitor,
        uint currentMonitorDpi,
        uint fallbackExpectedDpi,
        uint windowDpi,
        double? xamlScale,
        bool expectedStale)
        => Assert.Equal(
            expectedStale,
            FlyoutWindow.IsWindowDpiStale(
                isOnMonitor, currentMonitorDpi, fallbackExpectedDpi, windowDpi, xamlScale));

    [Theory]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, false, false, false, true)]
    [InlineData(true, false, true, false, true)]
    [InlineData(true, true, false, true, true)]
    [InlineData(true, true, false, false, false)]
    // Never destroy a visible flyout mid-toggle; let hide/reopen or WM_DPICHANGED handle it.
    [InlineData(true, true, true, true, false)]
    public void ShouldRecreateFlyout_RebuildsOnlyMissingDeadOrHiddenStaleWindows(
        bool exists,
        bool isAlive,
        bool isShown,
        bool hasStaleDpi,
        bool expectedRecreate)
        => Assert.Equal(
            expectedRecreate,
            TaskBarManager.ShouldRecreateFlyout(exists, isAlive, isShown, hasStaleDpi));
}
