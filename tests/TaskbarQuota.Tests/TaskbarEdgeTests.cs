using System.Collections.Generic;
using TaskbarQuota.Interop;
using TaskbarQuota.Taskbar;

namespace TaskbarQuota.Tests;

/// <summary>
/// Left/right (and top) taskbars: edge classification, the vertical usable lane, axis-tagged saved
/// positions, and sideways flyout placement.
/// </summary>
public class TaskbarEdgeTests
{
    private static RECT R(int left, int top, int right, int bottom)
        => new() { left = left, top = top, right = right, bottom = bottom };

    private static readonly RECT Monitor = R(0, 0, 1920, 1080);

    [Theory]
    // Expected values are TaskbarEdge ordinals: Bottom=0, Top=1, Left=2, Right=3.
    [InlineData(0, 1040, 1920, 1080, 0)]
    [InlineData(0, 0, 1920, 40, 1)]
    [InlineData(0, 0, 56, 1080, 2)]
    [InlineData(1864, 0, 1920, 1080, 3)]
    public void Detect_ClassifiesDockedBarByNearestMonitorEdge(
        int left, int top, int right, int bottom, int expectedOrdinal)
    {
        Assert.Equal((TaskbarEdge)expectedOrdinal, TaskbarEdgeDetection.Detect(R(left, top, right, bottom), Monitor));
    }

    [Fact]
    public void Detect_UsesMonitorOriginForSecondaryDisplays()
    {
        var secondary = R(1920, 0, 3840, 1080);

        Assert.Equal(TaskbarEdge.Left, TaskbarEdgeDetection.Detect(R(1920, 0, 1976, 1080), secondary));
        Assert.Equal(TaskbarEdge.Right, TaskbarEdgeDetection.Detect(R(3784, 0, 3840, 1080), secondary));
        Assert.Equal(TaskbarEdge.Bottom, TaskbarEdgeDetection.Detect(R(1920, 1040, 3840, 1080), secondary));
    }

    [Fact]
    public void Detect_AutoHideBarParkedPartlyOffScreen_StaysOnItsEdge()
    {
        // Auto-hide left bar slid 2px off the monitor: only its left distance is small.
        Assert.Equal(TaskbarEdge.Left, TaskbarEdgeDetection.Detect(R(-2, 0, 54, 1080), Monitor));
        Assert.Equal(TaskbarEdge.Bottom, TaskbarEdgeDetection.Detect(R(0, 1042, 1920, 1082), Monitor));
    }

    [Fact]
    public void Detect_InvalidRects_FallBackToBottom()
    {
        Assert.Equal(TaskbarEdge.Bottom, TaskbarEdgeDetection.Detect(default, Monitor));
        Assert.Equal(TaskbarEdge.Bottom, TaskbarEdgeDetection.Detect(R(0, 1040, 1920, 1080), default));
    }

    [Theory]
    [InlineData(2, true)] // Left
    [InlineData(3, true)] // Right
    [InlineData(1, false)] // Top
    [InlineData(0, false)] // Bottom
    public void IsVertical_OnlyLeftAndRight(int edgeOrdinal, bool expected)
        => Assert.Equal(expected, ((TaskbarEdge)edgeOrdinal).IsVertical());

    [Fact]
    public void ComputeUsableVerticalBounds_StopsBeforeTrayCluster()
    {
        // Left bar, clock/tray cluster occupying the bottom 180px.
        var bounds = TaskBarWidget.ComputeUsableVerticalBounds(
            R(0, 0, 56, 1080), R(0, 900, 56, 1080), clearance: 6);

        Assert.Equal((0, 894), bounds);
    }

    [Fact]
    public void ComputeUsableVerticalBounds_NoTray_LeavesClearanceAtFarEnd()
    {
        var bounds = TaskBarWidget.ComputeUsableVerticalBounds(
            R(0, 0, 56, 1080), notificationRect: null, clearance: 6);

        Assert.Equal((0, 1074), bounds);
    }

    [Fact]
    public void ComputeUsableVerticalBounds_TrayCoveringWholeBar_ClampsToEmptyLane()
    {
        var bounds = TaskBarWidget.ComputeUsableVerticalBounds(
            R(0, 0, 56, 1080), R(0, 0, 56, 1080), clearance: 6);

        Assert.Equal((0, 0), bounds);
    }

    [Fact]
    public void FilterContainerRects_Vertical_MeasuresSpanAlongYNotWidth()
    {
        // An icon is as wide as the bar but short along Y; a UIA container spans most of Y.
        // Measuring width (the horizontal rule) would drop every icon and keep the container.
        var kept = TaskBarWidget.FilterContainerRects(
            new List<RECT> { R(4, 100, 52, 148), R(0, 0, 56, 1080) }, axisLength: 1080, vertical: true);

        Assert.Single(kept);
        Assert.Equal(100, kept[0].top);
    }

    [Fact]
    public void FilterOffBandRects_Vertical_DropsPopupsBesideTheBar()
    {
        // Left bar band is client x in [0,56); a flyout to its right must not erase the lane.
        var kept = TaskBarWidget.FilterOffBandRects(
            new List<RECT> { R(60, 100, 300, 148), R(4, 100, 52, 148) },
            taskbarHeight: 56, vertical: true);

        Assert.Single(kept);
        Assert.Equal(4, kept[0].left);
    }

    [Theory]
    [InlineData("V:120", true, 120)]
    [InlineData("H:120", false, 120)]
    [InlineData("120", false, 120)] // legacy untagged value: horizontal X
    [InlineData("V:0", true, 0)]
    public void TryParseAxisPosition_AcceptsPositionsTaggedForThisOrientation(
        string text, bool vertical, int expected)
    {
        Assert.True(TaskBarWidget.TryParseAxisPosition(text, vertical, out int offset));
        Assert.Equal(expected, offset);
    }

    [Theory]
    [InlineData("V:120", false)] // vertical Y must not replay on a horizontal bar
    [InlineData("H:120", true)] // horizontal X must not replay on a vertical bar
    [InlineData("120", true)] // legacy untagged X must not replay as Y
    [InlineData("garbage", true)]
    [InlineData("", false)]
    [InlineData(null, true)]
    public void TryParseAxisPosition_RejectsPositionsFromTheOtherOrientation(string? text, bool vertical)
    {
        Assert.False(TaskBarWidget.TryParseAxisPosition(text, vertical, out int offset));
        Assert.Equal(-1, offset);
    }

    [Fact]
    public void ComputePlacement_LeftBar_OpensToTheRightOfTheAnchor()
    {
        // Work area excludes the 56px left bar; anchor is inside the bar.
        var result = FlyoutLayout.ComputePlacement(
            anchorLeft: 0, anchorTop: 300, anchorRight: 56, anchorBottom: 380,
            workLeft: 56, workTop: 0, workRight: 1920, workBottom: 1040,
            width: 450, height: 300, gap: 8, edge: TaskbarEdge.Left);

        Assert.Equal(56 + 8, result.X);
        Assert.Equal(300, result.Y);
        Assert.Equal(450, result.Width);
        Assert.Equal(300, result.Height);
    }

    [Fact]
    public void ComputePlacement_RightBar_OpensToTheLeftOfTheAnchor()
    {
        var result = FlyoutLayout.ComputePlacement(
            anchorLeft: 1864, anchorTop: 300, anchorRight: 1920, anchorBottom: 380,
            workLeft: 0, workTop: 0, workRight: 1864, workBottom: 1040,
            width: 450, height: 300, gap: 8, edge: TaskbarEdge.Right);

        Assert.Equal(1864 - 450 - 8, result.X);
        Assert.Equal(300, result.Y);
    }

    [Fact]
    public void ComputePlacement_RightBar_FallsBackToRoomierSideWhenPreferredSideCannotFit()
    {
        // Short work area: left of the anchor has 692px, right of it only 36px.
        var result = FlyoutLayout.ComputePlacement(
            anchorLeft: 700, anchorTop: 100, anchorRight: 756, anchorBottom: 180,
            workLeft: 0, workTop: 0, workRight: 800, workBottom: 600,
            width: 450, height: 300, gap: 8, edge: TaskbarEdge.Right);

        Assert.Equal(700 - 450 - 8, result.X);
        Assert.Equal(450, result.Width);
    }

    [Fact]
    public void ComputePlacement_TopBar_PrefersBelowTheAnchor()
    {
        var result = FlyoutLayout.ComputePlacement(
            anchorLeft: 100, anchorTop: 0, anchorRight: 300, anchorBottom: 40,
            workLeft: 0, workTop: 40, workRight: 1920, workBottom: 1080,
            width: 450, height: 300, gap: 8, edge: TaskbarEdge.Top);

        Assert.False(result.PlacedAbove);
        Assert.Equal(40 + 8, result.Y);
        Assert.Equal(FlyoutOpenDirection.TopToBottom, result.Direction);
    }

    [Fact]
    public void ComputePlacement_LeftBar_OpensLeftToRight()
    {
        var result = FlyoutLayout.ComputePlacement(
            anchorLeft: 0, anchorTop: 120, anchorRight: 48, anchorBottom: 230,
            workLeft: 48, workTop: 0, workRight: 1920, workBottom: 1080,
            width: 450, height: 300, gap: 8, edge: TaskbarEdge.Left);

        Assert.Equal(48 + 8, result.X);
        Assert.Equal(120, result.Y);
        Assert.Equal(FlyoutOpenDirection.LeftToRight, result.Direction);
    }

    [Fact]
    public void ComputePlacement_RightBar_OpensRightToLeft()
    {
        var result = FlyoutLayout.ComputePlacement(
            anchorLeft: 1872, anchorTop: 120, anchorRight: 1920, anchorBottom: 230,
            workLeft: 0, workTop: 0, workRight: 1872, workBottom: 1080,
            width: 450, height: 300, gap: 8, edge: TaskbarEdge.Right);

        Assert.Equal(1872 - 450 - 8, result.X);
        Assert.Equal(120, result.Y);
        Assert.Equal(FlyoutOpenDirection.RightToLeft, result.Direction);
    }

    [Fact]
    public void ComputePlacement_BottomBar_OpensBottomToTop()
    {
        var result = FlyoutLayout.ComputePlacement(
            anchorLeft: 1400, anchorTop: 1032, anchorRight: 1600, anchorBottom: 1080,
            workLeft: 0, workTop: 0, workRight: 1920, workBottom: 1032,
            width: 450, height: 300, gap: 8, edge: TaskbarEdge.Bottom);

        Assert.True(result.PlacedAbove);
        Assert.Equal(FlyoutOpenDirection.BottomToTop, result.Direction);
    }

    [Fact]
    public void VerticalLabelText_AdaptsLabelsForNarrowVerticalBar()
    {
        Assert.Equal("5h", Controls.WidgetSummary.VerticalLabelText("5-hour", WidgetDensityMode.Normal));
        Assert.Equal("7d", Controls.WidgetSummary.VerticalLabelText("Weekly", WidgetDensityMode.Normal));
        Assert.Equal("5h", Controls.WidgetSummary.VerticalLabelText("Session", WidgetDensityMode.Normal, windowMinutes: 300));
        Assert.Equal("1d", Controls.WidgetSummary.VerticalLabelText("Session", WidgetDensityMode.Normal, windowMinutes: 1440));
        Assert.Equal("Extra", Controls.WidgetSummary.VerticalLabelText("Add'l usage", WidgetDensityMode.Normal));
        Assert.Equal(string.Empty, Controls.WidgetSummary.VerticalLabelText("Session", WidgetDensityMode.UltraCompact));
        Assert.Equal(string.Empty, Controls.WidgetSummary.VerticalLabelText("Weekly", WidgetDensityMode.UltraCompact));
        Assert.Equal("Credits", Controls.WidgetSummary.VerticalLabelText("Credits", WidgetDensityMode.UltraCompact));
    }

    [Fact]
    public void VerticalFitsInline_ShortLabelAndPercentFit_LongValuesStack()
    {
        Assert.True(Controls.WidgetSummary.VerticalFitsInline("5h", hasGlyph: false, "42%", innerWidth: 42));
        Assert.True(Controls.WidgetSummary.VerticalFitsInline("7d", hasGlyph: false, "100%", innerWidth: 42));
        Assert.False(Controls.WidgetSummary.VerticalFitsInline("Credits", hasGlyph: false, "120/300", innerWidth: 42));
        Assert.False(Controls.WidgetSummary.VerticalFitsInline("Balance", hasGlyph: false, "$12.50", innerWidth: 42));
    }

    [Fact]
    public void VerticalDesiredHeight_TwoRowTileIsCompactAndScalesByModeAndDensity()
    {
        var rows = new[]
        {
            new Controls.WidgetSummary.WidgetUsageRow("5-hour", 42, "42%", "2h 15m"),
            new Controls.WidgetSummary.WidgetUsageRow("Weekly", 18, "18%", "4d"),
        };

        int normalBarsAndPct = Controls.WidgetSummary.CalculateVerticalDesiredHeight(
            rows, WidgetDisplayMode.BarsAndPercentages, WidgetDensityMode.Normal, 48);
        int normalBarsOnly = Controls.WidgetSummary.CalculateVerticalDesiredHeight(
            rows, WidgetDisplayMode.BarsOnly, WidgetDensityMode.Normal, 48);
        int normalPctOnly = Controls.WidgetSummary.CalculateVerticalDesiredHeight(
            rows, WidgetDisplayMode.PercentagesOnly, WidgetDensityMode.Normal, 48);
        int ultraCompact = Controls.WidgetSummary.CalculateVerticalDesiredHeight(
            rows, WidgetDisplayMode.BarsAndPercentages, WidgetDensityMode.UltraCompact, 48);

        // Two-row vertical tile should comfortably stay compact so 2 tiles fit in a 1080p top lane.
        Assert.InRange(normalBarsAndPct, 90, 125);
        Assert.True(ultraCompact < normalBarsAndPct);
        Assert.True(normalPctOnly < normalBarsAndPct);
        Assert.True(normalBarsOnly < normalBarsAndPct);
    }

    [Fact]
    public void ShouldUseVerticalBarMeters_OnlyForBarsOnlyWithOneToThreeBarRows()
    {
        var twoBars = new[]
        {
            new Controls.WidgetSummary.WidgetUsageRow("5-hour", 42, "42%", "2h 15m"),
            new Controls.WidgetSummary.WidgetUsageRow("Weekly", 18, "18%", "4d"),
        };
        var fourBars = new[]
        {
            new Controls.WidgetSummary.WidgetUsageRow("5-hour", 42, "42%"),
            new Controls.WidgetSummary.WidgetUsageRow("Weekly", 18, "18%"),
            new Controls.WidgetSummary.WidgetUsageRow("Credits", 50, "50%"),
            new Controls.WidgetSummary.WidgetUsageRow("Extra", 10, "10%"),
        };
        var textOnly = new[]
        {
            new Controls.WidgetSummary.WidgetUsageRow("Balance", 0, "$12.50", HasBar: false),
        };

        Assert.True(Controls.WidgetSummary.ShouldUseVerticalBarMeters(twoBars, WidgetDisplayMode.BarsOnly));
        Assert.False(Controls.WidgetSummary.ShouldUseVerticalBarMeters(twoBars, WidgetDisplayMode.BarsAndPercentages));
        Assert.False(Controls.WidgetSummary.ShouldUseVerticalBarMeters(twoBars, WidgetDisplayMode.PercentagesOnly));
        Assert.False(Controls.WidgetSummary.ShouldUseVerticalBarMeters(fourBars, WidgetDisplayMode.BarsOnly));
        Assert.False(Controls.WidgetSummary.ShouldUseVerticalBarMeters(textOnly, WidgetDisplayMode.BarsOnly));
    }

    [Fact]
    public void TryDetect_InvalidMonitorRect_ReportsUnknownEdge()
    {
        Assert.False(TaskbarEdgeDetection.TryDetect(R(1864, 0, 1920, 1080), default, out _));
        Assert.False(TaskbarEdgeDetection.TryDetect(R(0, 1040, 1920, 1080), default, out _));
        Assert.True(TaskbarEdgeDetection.TryDetect(R(1864, 0, 1920, 1080), Monitor, out var edge));
        Assert.Equal(TaskbarEdge.Right, edge);
    }

    [Fact]
    public void GetPositionPath_VerticalBar_UsesIsolatedVerticalFileSet()
    {
        string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tq-edge-test-{System.Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        try
        {
            var horizontal = new TaskbarWindowTarget(
                Handle: (nint)1, IsPrimary: true, DisplayKey: "DISPLAY1", Edge: TaskbarEdge.Bottom);
            var vertical = new TaskbarWindowTarget(
                Handle: (nint)1, IsPrimary: true, DisplayKey: "DISPLAY1", Edge: TaskbarEdge.Left);

            string hPath = horizontal.GetPositionPath(tempDir);
            string vPath = vertical.GetPositionPath(tempDir);

            Assert.NotEqual(hPath, vPath);
            Assert.EndsWith(".vertical", vPath);
            Assert.DoesNotContain(".vertical", hPath);
        }
        finally
        {
            System.IO.Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void IsAutoHideTaskbarOffscreen_DetectsPartiallyOffscreenPeekingBarsOnAllEdges()
    {
        var bounds = new Windows.Graphics.RectInt32(0, 0, 1920, 1080);

        // Visible docked bars stay inside bounds.
        Assert.False(TaskbarStructureWatcher.IsAutoHideTaskbarOffscreen(R(0, 1032, 1920, 1080), bounds));
        Assert.False(TaskbarStructureWatcher.IsAutoHideTaskbarOffscreen(R(0, 0, 1920, 48), bounds));
        Assert.False(TaskbarStructureWatcher.IsAutoHideTaskbarOffscreen(R(0, 0, 56, 1080), bounds));
        Assert.False(TaskbarStructureWatcher.IsAutoHideTaskbarOffscreen(R(1864, 0, 1920, 1080), bounds));

        // Auto-hidden bars typically leave a 2px activation strip inside the display while sliding past the edge.
        Assert.True(TaskbarStructureWatcher.IsAutoHideTaskbarOffscreen(R(0, 1078, 1920, 1126), bounds));
        Assert.True(TaskbarStructureWatcher.IsAutoHideTaskbarOffscreen(R(0, -46, 1920, 2), bounds));
        Assert.True(TaskbarStructureWatcher.IsAutoHideTaskbarOffscreen(R(-54, 0, 2, 1080), bounds));
        Assert.True(TaskbarStructureWatcher.IsAutoHideTaskbarOffscreen(R(1918, 0, 1974, 1080), bounds));
    }

    [Fact]
    public void TaskbarSpace_MixedOrientationDisplays_KeepHorizontalAndVerticalTileSpansSeparate()
    {
        try
        {
            TaskbarSpace.ResetAvailableWidth();
            TaskbarSpace.ReportAvailableWidth("DISP_H", 600, isPrimary: true, isVertical: false);
            TaskbarSpace.ReportAvailableWidth("DISP_V", 400, isPrimary: false, isVertical: true);

            TaskbarSpace.RecordTileWidth("DISP_H", Usage.ProviderId.Claude, 405, isVertical: false);
            TaskbarSpace.RecordTileWidth("DISP_V", Usage.ProviderId.Claude, 110, isVertical: true);

            Assert.True(TaskbarSpace.TryGetTileWidth("DISP_H", Usage.ProviderId.Claude, isVertical: false, out int hSpan));
            Assert.True(TaskbarSpace.TryGetTileWidth("DISP_V", Usage.ProviderId.Claude, isVertical: true, out int vSpan));
            Assert.Equal(405, hSpan);
            Assert.Equal(110, vSpan);

            // Vertical estimate for an unrendered provider stays vertical-scaled, not horizontal 405px.
            Assert.True(Services.PinBudgetService.EstimateTileWidth(3, isVertical: true) < 200);
            Assert.True(Services.PinBudgetService.EstimateTileWidth(3, isVertical: false) >= 400);

            // SelectDropsForDisplays respects per-display TileWidths so a horizontal 405px width does not evict
            // a provider that fits comfortably (110px) on a 260px vertical display.
            var displays = new[]
            {
                new Services.PinBudgetDisplay(
                    "DISP_H",
                    AvailableWidth: 900,
                    Providers: new[] { Usage.ProviderId.Claude, Usage.ProviderId.Codex },
                    IsVertical: false,
                    TileWidths: new Dictionary<Usage.ProviderId, int>
                    {
                        [Usage.ProviderId.Claude] = 405,
                        [Usage.ProviderId.Codex] = 405,
                    }),
                new Services.PinBudgetDisplay(
                    "DISP_V",
                    AvailableWidth: 260,
                    Providers: new[] { Usage.ProviderId.Claude, Usage.ProviderId.Codex },
                    IsVertical: true,
                    TileWidths: new Dictionary<Usage.ProviderId, int>
                    {
                        [Usage.ProviderId.Claude] = 110,
                        [Usage.ProviderId.Codex] = 110,
                    }),
            };
            var dropped = Services.PinBudgetService.SelectDropsForDisplays(
                new[] { (Usage.ProviderId.Claude, 405), (Usage.ProviderId.Codex, 405) },
                displays,
                maxCount: 2);
            Assert.Empty(dropped);
        }
        finally
        {
            TaskbarSpace.ResetAvailableWidth();
        }
    }
}
