using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SystemAutorun.App.Controls;
using SystemAutorun.App.Services;
using SystemAutorun.App.ViewModels;
using SystemAutorun.Core.Models;
using SystemAutorun.Core.Monitoring;
using Path = System.IO.Path;
using Point = System.Windows.Point;

namespace SystemAutorun.IntegrationTests;

[Collection(nameof(WpfWindowCollection))]
public sealed class HistoryCoverageAndFifteenDayUiTests
{
    [Fact]
    public void FormatterHandlesAllCoverageStatesAndLegacyNullCoverage()
    {
        var start = new DateTimeOffset(2026, 11, 26, 12, 51, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2026, 12, 6, 7, 55, 0, TimeSpan.Zero);

        var partialSummarized = new HistoryCoverage(start, end, HasGaps: true, RetentionTruncated: false, IsSummarized: true, ResolutionSeconds: 300,
            Note: "Requested window contains unknown or unrecorded time.", BoundsAreExact: true);
        var summary = HistoryCoverageFormatter.FormatConciseSummary(partialSummarized, start, end, truncated: false, warning: null, fallbackLabel: "最近15天");
        Assert.Contains("记录 ", summary);
        Assert.Contains("含缺失时段", summary);
        Assert.Contains("小时汇总(5分)", summary);
        Assert.DoesNotContain("归档记录范围", summary);
        Assert.False(HistoryCoverageFormatter.HasAlert(partialSummarized, truncated: false, warning: null));

        var outerBounds = partialSummarized with { BoundsAreExact = false, HasGaps = false };
        var outerSummary = HistoryCoverageFormatter.FormatConciseSummary(outerBounds, start, end, truncated: false, warning: null, fallbackLabel: "最近15天");
        Assert.StartsWith("归档记录范围 ", outerSummary);
        Assert.DoesNotContain("含缺失时段", outerSummary);
        Assert.Contains("小时汇总(5分)", outerSummary);

        var retentionTruncated = new HistoryCoverage(start, end, HasGaps: true, RetentionTruncated: true, IsSummarized: true, ResolutionSeconds: 300,
            Note: "Older history was removed by retention/capacity; missing time is unknown.", BoundsAreExact: true);
        var retentionSummary = HistoryCoverageFormatter.FormatConciseSummary(retentionTruncated, start, end, truncated: true,
            warning: "Older history was removed by retention/capacity; missing time is unknown.", fallbackLabel: "最近15天");
        Assert.Contains("容量截断", retentionSummary);
        Assert.Contains("含缺失时段", retentionSummary);
        Assert.Contains("小时汇总(5分)", retentionSummary);
        Assert.True(HistoryCoverageFormatter.HasAlert(retentionTruncated, truncated: true, warning: null));

        var corruptSummary = HistoryCoverageFormatter.FormatConciseSummary(
            new HistoryCoverage(start, end, HasGaps: true, RetentionTruncated: false, IsSummarized: true, ResolutionSeconds: 300, BoundsAreExact: true),
            start, end, truncated: true, warning: "Retained hourly summary is invalid or unavailable; missing time is unknown.", fallbackLabel: "最近15天");
        Assert.Contains("汇总归档损坏", corruptSummary);
        Assert.Contains("含缺失时段", corruptSummary);
        Assert.True(HistoryCoverageFormatter.HasAlert(
            new HistoryCoverage(start, end, HasGaps: true, RetentionTruncated: false, IsSummarized: true, ResolutionSeconds: 300),
            truncated: true, warning: "Retained hourly summary is invalid or unavailable; missing time is unknown."));

        var emptyCoverage = new HistoryCoverage(null, null, HasGaps: true, RetentionTruncated: false, IsSummarized: false, ResolutionSeconds: 10);
        Assert.Equal("无历史记录", HistoryCoverageFormatter.FormatConciseSummary(emptyCoverage, null, null, truncated: false, warning: null, fallbackLabel: "最近15天"));
        Assert.Contains("没有历史记录", HistoryCoverageFormatter.FormatHealthState(emptyCoverage, null, null, truncated: false, warning: null));

        // Legacy Agent (Coverage == null) stays compatible and never injects spurious truncation badges when warning is null.
        var legacySummary = HistoryCoverageFormatter.FormatConciseSummary(null, start, end, truncated: true, warning: null, fallbackLabel: "最近1周");
        Assert.StartsWith("记录 ", legacySummary);
        Assert.DoesNotContain("截断", legacySummary);
        Assert.DoesNotContain("10秒源", legacySummary);
        Assert.False(HistoryCoverageFormatter.HasAlert(null, truncated: true, warning: null));
    }

    [Fact]
    public void ResourcePlotProjectionEnforcesZeroSampleGapsAndBreakBeforeWithoutZeroFilling()
    {
        var to = new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero);
        var from = to.AddHours(-360);
        var widthSeconds = 360 * 3600d / 4;
        var points = new ResourceHistoryPoint[]
        {
            new(from.AddSeconds(widthSeconds * 0.5), "epoch-1", CpuPercent: 25, MemoryBytes: 1L << 30, SampleCount: 10, BreakBefore: false),
            // Defensive check: even if a buggy producer supplied a value on SampleCount == 0, UI must treat it as missing.
            new(from.AddSeconds(widthSeconds * 1.5), "epoch-1", CpuPercent: 0, MemoryBytes: 0, SampleCount: 0, BreakBefore: true),
            new(from.AddSeconds(widthSeconds * 2.5), "epoch-1", CpuPercent: 35, MemoryBytes: 2L << 30, SampleCount: 12, BreakBefore: true),
            new(from.AddSeconds(widthSeconds * 3.5), "epoch-1", CpuPercent: 40, MemoryBytes: 2L << 30, SampleCount: 15, BreakBefore: false),
        };
        var result = new ResourceHistoryResult(1, ResourceHistorySource.Durable, null, null, from, to, 10, widthSeconds,
            points, from, to, Truncated: false, Warning: null);

        var series = ResourcePlotSeries.From(result);
        Assert.Equal(4, series.Cpu.Count);
        Assert.Equal(25, series.Cpu[0].Value);
        Assert.Null(series.Cpu[1].Value);
        Assert.True(series.Cpu[1].BreakBefore);
        Assert.Equal(35, series.Cpu[2].Value);
        Assert.True(series.Cpu[2].BreakBefore);
        Assert.False(DashboardPlot.CanConnect(series.Cpu[0], series.Cpu[2], DashboardPlot.MaximumRenderGap));
        Assert.True(DashboardPlot.CanConnect(series.Cpu[2], series.Cpu[3], DashboardPlot.MaximumRenderGap));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FifteenDayWindowAndCoverageStatesRenderCleanlyAcrossHostRemoteAndService(bool light) =>
        ResourceDashboardWindowTests.WithResourceWindow(light, async (model, main, source) =>
        {
            ColorStateAssist.SetReduceMotion(main, true);
            var theme = light ? "light" : "dark";
            var capturedHealthQueries = new List<MonitoringHistoryQuery>();
            var capturedResourceQueries = new List<ResourceHistoryQuery>();

            // Build durable history helper covering 24h / 7d / 15d / 30d with realistic gap + hourly rollup metadata.
            string scenario = "gap-15d";
            source.HistoryReader = (query, _) =>
            {
                capturedHealthQueries.Add(query);
                return Task.FromResult(BuildHealthResult(query, scenario));
            };
            source.ResourceReader = (query, _) =>
            {
                capturedResourceQueries.Add(query);
                return Task.FromResult(BuildResourceResult(query, scenario));
            };

            // 1. Services view: cycle 24h, 7d, 15d (360h), 30d (720h) and capture narrow 920x580 + standard 1152x648.
            model.CurrentPage = MainWindowViewModel.WorkloadsPage;
            foreach (var hours in new[] { 24, 168, 360, 720 })
            {
                await ResourceDashboardWindowTests.Choose(main.HealthWindowButton, hours.ToString(CultureInfo.InvariantCulture));
                await model.DashboardHistoryTask;
                await model.ResourceHistoryTask;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                main.UpdateLayout();

                Assert.Equal(hours, model.DashboardWindowHours);
                Assert.Equal(hours == 360, model.IsFifteenDaysWindow);
                Assert.Equal(TimeSpan.FromHours(hours), capturedHealthQueries[^1].To - capturedHealthQueries[^1].From);
                Assert.Equal(TimeSpan.FromHours(hours), capturedResourceQueries[^1].To - capturedResourceQueries[^1].From);
                Assert.Equal(ResourceHistorySource.Durable, capturedResourceQueries[^1].Source);

                var notice = Assert.IsType<TextBlock>(main.FindName("ServiceHistoryNoticeText"));
                Assert.Equal(Visibility.Visible, notice.Visibility);
                Assert.True(notice.TranslatePoint(new Point(notice.ActualWidth, 0), main).X <= main.ServiceUptime.TranslatePoint(new Point(), main).X + 0.5);

                if (hours == 360)
                {
                    Assert.Equal("最近15天", model.DashboardHealthWindowLabel);
                    Assert.Contains("含缺失时段", model.DashboardHistoryNotice);
                    Assert.Contains("小时汇总(5分)", model.DashboardHistoryNotice);
                    foreach (var (w, h) in new[] { (920, 580), (1152, 648) })
                    {
                        main.Width = w; main.Height = h;
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); main.UpdateLayout();
                        Assert.True(notice.TranslatePoint(new Point(notice.ActualWidth, 0), main).X <= main.ServiceUptime.TranslatePoint(new Point(), main).X + 0.5);
                        StartupGuiWindowTests.CaptureStateEvidence(main, $"v15d-service-360h-gap-{theme}-{w}x{h}.png");
                    }
                }
                else if (light == false && hours is 24 or 168 or 720)
                {
                    main.Width = 1152; main.Height = 648;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); main.UpdateLayout();
                    StartupGuiWindowTests.CaptureStateEvidence(main, $"v15d-service-{hours}h-{theme}-1152x648.png");
                }
            }

            // 2. Host view (Local): inspect 24h / 7d / 15d / 30d + edge scenarios (empty, retention-truncated, corrupt archive, full 15d).
            model.CurrentPage = MainWindowViewModel.OverviewPage;
            var charts = main.MonitoringTabs.HostCharts;
            var hostCaption = Assert.IsType<TextBlock>(charts.FindName("HostResourceCaptionText"));

            foreach (var (sc, expectedFragment, expectAlert) in new[]
            {
                ("gap-15d", "含缺失时段", false),
                ("empty", "无历史记录", false),
                ("retention-truncated", "容量截断", true),
                ("corrupt", "汇总归档损坏", true),
                ("full-15d", "归档记录范围", false),
            })
            {
                scenario = sc;
                // Switch away and back to force fresh durable fetch for the scenario.
                await ResourceDashboardWindowTests.Choose(charts.HostWindowButton, "24");
                await ResourceDashboardWindowTests.Choose(charts.HostWindowButton, "360");
                await model.ResourceHistoryTask;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                main.UpdateLayout();

                Assert.Equal(TimeSpan.FromHours(360), capturedResourceQueries[^1].To - capturedResourceQueries[^1].From);
                Assert.Contains(expectedFragment, model.DashboardResourceCaption);
                Assert.Equal(expectAlert, model.HasResourceCoverageWarning);

                foreach (var (w, h) in new[] { (920, 580), (1152, 648) })
                {
                    main.Width = w; main.Height = h;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); main.UpdateLayout();
                    Assert.True(hostCaption.TranslatePoint(new Point(hostCaption.ActualWidth, 0), charts).X <= charts.HostWindowButton.TranslatePoint(new Point(), charts).X + 0.5);
                    if (w == 920 || sc is "gap-15d" or "corrupt" or "full-15d")
                    {
                        StartupGuiWindowTests.CaptureStateEvidence(main, $"v15d-host-360h-{sc}-{theme}-{w}x{h}.png");
                    }
                }
            }

            // 3. Remote host view: confirm 15d (360h) requests carry RemoteHostId and exact 360h span.
            scenario = "gap-15d";
            var remoteDef = new RemoteHostDefinition
            {
                Id = "v15d-remote",
                Name = "魔法森林",
                Enabled = true,
                Platform = RemoteHostPlatform.Linux,
                Host = "192.0.2.99",
                Port = 22,
                UserName = "root",
                Authentication = RemoteAuthenticationMode.SshAgent,
                KnownHostsFile = Path.Combine(Path.GetTempPath(), "v15d-known-hosts"),
            };
            var remoteTab = new HostTabViewModel(remoteDef);
            var now = DateTimeOffset.UtcNow;
            var remoteSnapshot = new RemoteHostStatusSnapshot(remoteDef.Id, remoteDef.Name, remoteDef.Platform, remoteDef.Host,
                true, null, now, "magic-forest", "Ubuntu 24.04 LTS", TimeSpan.FromDays(12), 18.4, 8L << 30, 5L << 30,
                [], "10.0.0.8", 4096, 8192, 4, 140, 420);
            remoteTab.ApplyRemoteStatus(remoteSnapshot);
            model.Hosts.Add(remoteTab);
            model.SelectedHostTab = remoteTab;
            typeof(MainWindowViewModel).GetMethod("ApplyRemoteHostStatus", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(model, [remoteSnapshot]);
            await model.ResourceHistoryTask;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            Assert.Equal("v15d-remote", capturedResourceQueries[^1].RemoteHostId);
            Assert.Equal(TimeSpan.FromHours(360), capturedResourceQueries[^1].To - capturedResourceQueries[^1].From);
            Assert.Equal(ResourceHistorySource.Durable, capturedResourceQueries[^1].Source);
            Assert.Contains("小时汇总(5分)", model.DashboardResourceCaption);
        });

    private static MonitoringHistoryResult BuildHealthResult(MonitoringHistoryQuery query, string scenario)
    {
        var from = query.From;
        var to = query.To;
        var span = to - from;
        if (scenario == "empty")
        {
            return new MonitoringHistoryResult(1, query.TaskName, query.TaskIdentity, from, to, null, null,
                0, 0, span.TotalSeconds, null, 0, [], [], false, null,
                new HistoryCoverage(null, null, HasGaps: true, RetentionTruncated: false, IsSummarized: false, ResolutionSeconds: 10));
        }

        var first = from + TimeSpan.FromTicks(span.Ticks / 5);
        var gapStart = to - TimeSpan.FromHours(Math.Min(48, span.TotalHours * 0.25));
        var gapEnd = to - TimeSpan.FromHours(Math.Min(6, span.TotalHours * 0.08));
        var intervals = new HealthHistoryInterval[]
        {
            new(first, gapStart, ObservationHealth.Healthy),
            new(gapEnd, to, ObservationHealth.Healthy),
        };
        var coverage = new HistoryCoverage(first, to, HasGaps: true, RetentionTruncated: false,
            IsSummarized: span >= TimeSpan.FromHours(168), ResolutionSeconds: span >= TimeSpan.FromHours(168) ? 300 : 10,
            Note: "Requested window contains unknown or unrecorded time.", BoundsAreExact: true);
        var healthySeconds = (gapStart - first).TotalSeconds + (to - gapEnd).TotalSeconds;
        var unknownSeconds = Math.Max(0, span.TotalSeconds - healthySeconds);
        return new MonitoringHistoryResult(1, query.TaskName, query.TaskIdentity, from, to, to, first,
            healthySeconds, 0, unknownSeconds, 100, healthySeconds / span.TotalSeconds * 100, intervals, [], false, null, coverage);
    }

    private static ResourceHistoryResult BuildResourceResult(ResourceHistoryQuery query, string scenario)
    {
        var from = query.From;
        var to = query.To;
        var span = to - from;
        var count = query.BucketCount;
        var widthSeconds = span.TotalSeconds / count;
        var widthTicks = span.Ticks / (double)count;
        var points = new ResourceHistoryPoint[count];

        if (scenario == "empty")
        {
            for (var i = 0; i < count; i++)
            {
                var at = from.AddTicks((long)((i + 0.5) * widthTicks));
                points[i] = new ResourceHistoryPoint(at, null, SampleCount: 0, BreakBefore: true);
            }
            return new ResourceHistoryResult(1, query.Source, query.TaskName, query.TaskIdentity, from, to, 10, widthSeconds,
                points, null, null, false, null, query.RemoteHostId,
                new HistoryCoverage(null, null, HasGaps: true, RetentionTruncated: false, IsSummarized: false, ResolutionSeconds: 10));
        }

        var firstIndex = scenario == "full-15d" ? 0 : (int)(count * 0.30);
        var gapStartIdx = scenario == "full-15d" ? -1 : (int)(count * 0.80);
        var gapEndIdx = scenario == "full-15d" ? -1 : (int)(count * 0.92);
        var prevGap = true;
        for (var i = 0; i < count; i++)
        {
            var at = from.AddTicks((long)((i + 0.5) * widthTicks));
            var missing = i < firstIndex || (gapStartIdx >= 0 && i >= gapStartIdx && i < gapEndIdx);
            if (missing)
            {
                points[i] = new ResourceHistoryPoint(at, null, SampleCount: 0, BreakBefore: true);
                prevGap = true;
                continue;
            }
            var wave = Math.Sin(i * 0.12) * 14 + 34;
            points[i] = new ResourceHistoryPoint(at, "epoch-1",
                CpuPercent: Math.Clamp(wave, 5, 95),
                MemoryBytes: (long)((12 + Math.Cos(i * 0.08) * 2) * (1L << 30)),
                DiskReadBytesPerSecond: 1_500_000 + i * 2_000,
                DiskWriteBytesPerSecond: 600_000 + (i % 17) * 50_000,
                NetworkReceiveBytesPerSecond: 800_000 + (i % 13) * 75_000,
                NetworkSendBytesPerSecond: 300_000 + (i % 11) * 40_000,
                SampleCount: 12,
                BreakBefore: prevGap);
            prevGap = false;
        }

        var firstAt = points[firstIndex].At;
        var lastAt = points[^1].At;
        var isSummarized = span >= TimeSpan.FromHours(168);
        var (truncated, warning, retentionTruncated, boundsAreExact, covFirst, hasGaps) = scenario switch
        {
            "retention-truncated" => (true, "Older history was removed by retention/capacity; missing time is unknown.", true, true, firstAt, true),
            "corrupt" => (true, "Retained hourly summary is invalid or unavailable; missing time is unknown.", false, true, firstAt, true),
            "full-15d" => (false, (string?)null, false, false, from.AddMinutes(-20), false),
            _ => (false, (string?)null, false, true, firstAt, true),
        };
        var coverage = new HistoryCoverage(covFirst, lastAt, hasGaps, retentionTruncated, isSummarized, isSummarized ? 300 : 10,
            warning ?? (hasGaps ? "Requested window contains missing or unknown resource captures." : null), boundsAreExact);
        return new ResourceHistoryResult(1, query.Source, query.TaskName, query.TaskIdentity, from, to, 10, widthSeconds,
            points, firstAt, lastAt, truncated, warning, query.RemoteHostId, coverage);
    }
}
