using System.Reflection;
using System.Windows;
using System.Windows.Media;
using SystemAutorun.App.Controls;
using SystemAutorun.App.Services;
using SystemAutorun.Core.Models;

namespace SystemAutorun.IntegrationTests;

[Collection(nameof(WpfWindowCollection))]
public sealed class PlotRefreshTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch;

    [Fact]
    public void SlidingWindowSharesOnlyUnchangedPointsAndRechecksNewLeftBoundary()
    {
        RecentResourceHistoryResult Result(int offset) => new(2, ResourceHistorySource.RecentSeconds, null, null,
            At.AddSeconds(offset), At.AddSeconds(offset + 3), 1000, 1,
            Enumerable.Range(offset, 4).Select(i => new ResourceHistoryPoint(At.AddSeconds(i), "a",
                i == 3 ? 10 + offset : 10, 900, BreakBefore: i == 2 && offset == 1)).ToArray(),
            At, At.AddSeconds(offset + 3), false, null, Guid.Empty.ToString("N"));
        var before = ResourcePlotSeries.From(Result(0));
        var current = ResourcePlotSeries.From(Result(1), before);
        var expected = ResourcePlotSeries.From(Result(1));
        Assert.Equal(expected.Cpu.ToArray(), current.Cpu);
        Assert.Equal(expected.Memory.ToArray(), current.Memory);
        Assert.True(current.Cpu[0].BreakBefore);
        Assert.True(current.Cpu[1].BreakBefore);
        Assert.NotSame(before.Cpu[3], current.Cpu[2]);
        Assert.Same(before.Memory[3], current.Memory[2]);
        Assert.False(before.Cpu[2].BreakBefore);
    }

    [Fact]
    public void PulseMergeHandlesGapsDuplicateTimesAndReorderedSamples()
    {
        PlotPoint[] before = [new(At, 1), new(At.AddSeconds(1), null), new(At.AddSeconds(3), 3)];
        PlotPoint[] next = [new(At.AddSeconds(1), 1), new(At.AddSeconds(2), 1), new(At.AddSeconds(4), 8)];
        Assert.Equal([true, false, true], DataChangeRegions.Trend(before, next, null, null));
        Assert.Equal([true, true, false], DataChangeRegions.Trend(before, [next[2], next[0], next[1]], null, null));
        Assert.Equal([false], DataChangeRegions.Trend([new(At, 4), new(At, 7)], [new(At, 7)], null, null));
    }

    [Fact]
    public Task VisibleWindowRetainsInteriorSamplesEvenWhenTheInputIsUnordered() =>
        GuiConfigurationControlTests.RunStaAsync(() =>
        {
            var plot = new DashboardPlot
            {
                EndAt = At.AddSeconds(10), WindowDuration = TimeSpan.FromSeconds(10),
                Points = new PlotPoint[] { new(At.AddSeconds(11), 98), new(At.AddSeconds(7), 42),
                    new(At.AddSeconds(2), 17), new(At.AddSeconds(-1), 99) }
            };
            plot.EnsureTrendDataPrepared();
            var visible = (PlotPoint[])typeof(DashboardPlot).GetField("_visiblePoints",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(plot)!;
            Assert.Equal([17d, 42d], visible.Select(p => p.Value!.Value));
            return Task.CompletedTask;
        });

    [Fact]
    public Task RefreshKeepsGridUntilScaleChangesAndSweepDoesNotBridgeGaps() =>
        GuiConfigurationControlTests.RunStaAsync(() =>
        {
            var plot = new DashboardPlot { WindowDuration = TimeSpan.FromSeconds(10), EndAt = At.AddSeconds(10),
                Width = 428, Height = 155, Points = new PlotPoint[] { new(At, 10), new(At.AddSeconds(5), 20) } };
            plot.Measure(new Size(428, 155));
            plot.Arrange(new Rect(0, 0, 428, 155));
            var render = typeof(DashboardPlot).GetMethod("OnRender", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<Action<DrawingContext>>(plot);
            object Grid()
            {
                using var dc = new DrawingVisual().RenderOpen();
                render(dc);
                return typeof(DashboardPlot).GetField("_cachedTrendChrome", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(plot)!;
            }
            var first = Grid();
            plot.Points = new PlotPoint[] { new(At, 11), new(At.AddSeconds(5), 21) };
            Assert.Same(first, Grid());
            plot.Points = new PlotPoint[] { new(At, 11), new(At.AddSeconds(5), 99) };
            Assert.NotSame(first, Grid());
            var lead = typeof(DashboardPlot).GetMethod("FindSweepLeadPoint", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<Func<IReadOnlyList<PlotPoint>, TrendScale, double, Point?>>(plot);
            var scale = new TrendScale(0, 100);
            PlotPoint[] pair = [new(At, 0), new(At.AddSeconds(5), 100)];
            Assert.Equal(new Point(112, 76), lead(pair, scale, 112));
            Assert.Null(lead([pair[0], pair[1] with { BreakBefore = true }], scale, 112));
            Assert.Null(lead([pair[0], new(At.AddSeconds(2), null), pair[1]], scale, 112));
            Assert.Null(lead([], scale, 112));
            Assert.Equal(new Point(212, 26), lead(pair, scale, 218));
            Assert.Null(lead(pair, scale, 219));
            return Task.CompletedTask;
        });
}
