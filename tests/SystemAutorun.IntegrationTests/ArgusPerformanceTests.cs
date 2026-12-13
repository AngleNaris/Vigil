using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SystemAutorun.Agent;
using SystemAutorun.App.Controls;
using SystemAutorun.App.Services;
using SystemAutorun.Core.Ipc;
using SystemAutorun.Core.Models;
using SystemAutorun.Core.Monitoring;
using SystemAutorun.Windows.Health;

namespace SystemAutorun.IntegrationTests;

// Run this filter alone in a fresh testhost. No HWND, App.Run or installed Agent.
[Collection(nameof(WpfWindowCollection))]
public sealed class ArgusPerformanceTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 13, 3, 0, 0, TimeSpan.Zero);
    private static readonly string? Output = Environment.GetEnvironmentVariable("VIGIL_BENCH_DIR");

    [Fact]
    public async Task SamplerAndPipe()
    {
        if (string.IsNullOrEmpty(Output)) { return; }
        Directory.CreateDirectory(Output);
        using var log = new StreamWriter(Path.Combine(Output, "agent.jsonl")) { AutoFlush = true };
        var clock = new Clock();
        await using var fixture = new ConfigurationControlPlaneTests.ServerFixture(monitorFactory: (workspace, instance) =>
            new AgentMonitor(workspace, new Source(clock), instance, null, "fixture-no-store", clock: clock,
                interval: TimeSpan.FromMilliseconds(500), healthInterval: TimeSpan.FromSeconds(10)));
        log.WriteLine(JsonSerializer.Serialize(new { Environment.ProcessId, fixture.Endpoint.PipeName }));
        await TimeAsync("sample", 601, async () =>
        {
            clock.Now = clock.Now.AddMilliseconds(500);
            await fixture.Monitor!.SampleOnceAsync();
        });
        var dashboard = new DashboardMonitoringClient(fixture.Client);
        var query = new ResourceHistoryQuery(clock.Now.AddMinutes(-5), clock.Now, 601);
        await TimeAsync("pipe", 120, async () =>
        {
            var result = await dashboard.ReadRecentResourcesAsync(query);
            Assert.Equal(601, result.Points.Count);
        });
        using var reader = new HostStatusReader();
        await TimeAsync("windows", 12, async () => { await reader.ReadAsync(); }, 500);

        async Task TimeAsync(string name, int count, Func<Task> step, int pause = 0)
        {
            for (var i = 0; i < 3; i++) { await step(); }
            var times = new double[count];
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            var allocated = GC.GetTotalAllocatedBytes(true);
            for (var i = 0; i < count; i++)
            {
                if (pause > 0) { await Task.Delay(pause); }
                var start = Stopwatch.GetTimestamp();
                await step();
                times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            var bytes = (GC.GetTotalAllocatedBytes(true) - allocated) / count;
            var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            Array.Sort(times);
            log.WriteLine(JsonSerializer.Serialize(new
            {
                name, count, mean = times.Average(), p50 = times[count / 2], p95 = times[(int)Math.Ceiling(count * .95) - 1], cpuMs, bytes
            }));
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = End;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Source(Clock clock) : IAgentMonitoringSource
    {
        public Task<IReadOnlyList<TaskSnapshot>> ObserveTasksAsync(AutorunConfiguration configuration, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<TaskSnapshot>>([]);
        public Task<IReadOnlyList<ManagedProcessSnapshot>> ObserveProcessesAsync(AutorunConfiguration configuration,
            IReadOnlyList<TaskSnapshot> observations, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ManagedProcessSnapshot>>([]);
        public Task<HostStatusSnapshot> ObserveHostAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new HostStatusSnapshot("fixture", "fixture", clock.Now, TimeSpan.Zero, 10, 1000, 500, [], []));
    }

    [Fact]
    public Task OffscreenResourcePipeline()
    {
        if (string.IsNullOrEmpty(Output)) { return Task.CompletedTask; }
        Directory.CreateDirectory(Output);
        return GuiConfigurationControlTests.RunStaAsync(() =>
        {
            var app = new App.App(runRuntimeStartup: false);
            app.InitializeComponent();
            ThemeService.Apply(ThemePreference.Dark, persist: null);
            using var log = new StreamWriter(Path.Combine(Output, "results.jsonl")) { AutoFlush = true };
            log.WriteLine(JsonSerializer.Serialize(new { Environment.ProcessId, Environment.Version, Environment.ProcessorCount }));
            Charts(log, 601, 500);
            Charts(log, 20000, 65);
            Resources(log);
            Shots(false);
            Shots(true);
            return Task.CompletedTask;
        }, TimeSpan.FromMinutes(4));
    }

    private static void Measure(TextWriter log, string name, int count, Action<int> step)
    {
        for (var i = 0; i < Math.Min(30, count); i++) { step(i); }
        var times = new double[count];
        using var process = Process.GetCurrentProcess();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var cpu = process.TotalProcessorTime;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++)
        {
            var start = Stopwatch.GetTimestamp();
            step(i);
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        var bytes = (GC.GetAllocatedBytesForCurrentThread() - allocated) / count;
        var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        Array.Sort(times);
        process.Refresh();
        log.WriteLine(JsonSerializer.Serialize(new
        {
            name, count, mean = times.Average(), p50 = times[count / 2], p95 = times[(int)Math.Ceiling(count * .95) - 1],
            overBudget = times.Count(t => t > 1000d / 60), cpuMs, bytes, privateBytes = process.PrivateMemorySize64
        }));
    }

    private static PlotPoint[] Signal(int n, double phase, double scale, bool gaps = false) =>
        Enumerable.Range(0, n).Select(i =>
        {
            var x = i * 600d / (n - 1);
            var v = 32 + 11 * Math.Sin(x / 21 + phase) + 4 * Math.Sin(x / 4 + phase)
                + 2 * Math.Sin(x * 1.7) + (x % 97 < 2 ? 35 : 0);
            return new PlotPoint(End.AddSeconds(x / 2 - 300), gaps && x is > 189 and < 239 ? null : v * scale);
        }).ToArray();

    private static void Charts(TextWriter log, int n, int count)
    {
        var primary = Signal(n, 0, 1);
        var secondary = Signal(n, 1, .55);
        var plot = new DashboardPlot { Width = 620, Height = 158, EndAt = End, WindowDuration = TimeSpan.FromMinutes(5),
            Points = primary, SecondaryPoints = secondary };
        plot.Measure(new Size(620, 158));
        plot.Arrange(new Rect(0, 0, 620, 158));
        var render = typeof(DashboardPlot).GetMethod("OnRender", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<DrawingContext>>(plot);
        var visual = new DrawingVisual();
        void Refresh(int i)
        {
            plot.EndAt = End.AddTicks(i % 2);
            using var dc = visual.RenderOpen();
            render(dc);
        }
        Measure(log, $"draw-{n}", count, Refresh);
        var bitmap = new RenderTargetBitmap(620, 158, 96, 96, PixelFormats.Pbgra32);
        Measure(log, $"raster-{n}", Math.Min(120, count), i =>
        {
            Refresh(i);
            bitmap.Clear();
            bitmap.Render(visual);
        });
        // Repeat both window positions. Catch alternating empty or stale frames as well as pixel drift.
        var hashes = new string[2];
        var pixels = new byte[620 * 158 * 4];
        for (var i = 0; i < 12; i++)
        {
            Refresh(i);
            bitmap.Clear();
            bitmap.Render(visual);
            bitmap.CopyPixels(pixels, 620 * 4, 0);
            var hash = Convert.ToHexString(SHA256.HashData(pixels));
            if (i < 2) { hashes[i] = hash; } else { Assert.Equal(hashes[i % 2], hash); }
        }
        log.WriteLine(JsonSerializer.Serialize(new { n, hashes }));
        Measure(log, $"pulse-{n}", count, _ => DataChangeRegions.Trend(primary, secondary, End, End));
        var lead = typeof(DashboardPlot).GetMethod("FindSweepLeadPoint", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<IReadOnlyList<PlotPoint>, TrendScale, double, Point?>>(plot);
        Measure(log, $"lead-{n}", count * 3, i => lead(primary, new(0, 100), 12 + i % 590));
    }

    private static void Resources(TextWriter log)
    {
        var ring = new ResourceHistoryBuffer();
        var rows = Enumerable.Range(0, 32).Select(i => new ResourceTaskSample($"job{i}", i.ToString("x64"),
            End, $"pid{i}", 21, 256000000)).ToArray();
        var host = new HostHistorySample(21, 8192000000, 16384000000, 300, 800, 101, 453);
        void Append(int i) => ring.Append(new(End.AddMilliseconds(i * 500L), "epoch", rows, host));
        Measure(log, "append32", 100000, Append);
        ring = new ResourceHistoryBuffer();
        for (var i = -600; i <= 0; i++) { Append(i); }
        var query = new ResourceHistoryQuery(End.AddMinutes(-5), End, 601);
        var agent = Guid.Empty.ToString("N");
        RecentResourceHistoryResult Query() => ring.QueryPrecise(query, End, 500, agent);
        var data = Query();
        Assert.Equal(601, data.Points.Count);
        Measure(log, "query601", 2200, _ => Query());
        var earlier = data with { Points = data.Points.Select(p => p with { At = p.At.AddMilliseconds(-500) }).ToArray() };
        var prior = ResourcePlotSeries.From(earlier);
        // The same harness runs against the original one-argument projector.
        var reuse = typeof(ResourcePlotSeries).GetMethod("From", BindingFlags.Static | BindingFlags.NonPublic,
            [typeof(RecentResourceHistoryResult), typeof(ResourcePlotSeries)])?
            .CreateDelegate<Func<RecentResourceHistoryResult, ResourcePlotSeries, ResourcePlotSeries>>();
        Measure(log, "project6", 1000, _ =>
        {
            if (reuse is null) { ResourcePlotSeries.From(data); } else { reuse(data, prior); }
        });
        var line = JsonSerializer.Serialize(new AgentResponse("test", true, data), AgentProtocol.JsonOptions) + "\r\n";
        log.WriteLine(JsonSerializer.Serialize(new { utf8Bytes = Encoding.UTF8.GetByteCount(line) }));
        var read = typeof(AgentClient).GetMethod("ReadResponseLineAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<TextReader, CancellationToken, Task<string?>>>();
        Measure(log, "frame601", 600, _ =>
        {
            using var reader = new StringReader(line);
            var result = read(reader, default).GetAwaiter().GetResult();
            Assert.Equal(line.Length - 2, result!.Length);
        });
        Measure(log, "queryToClient", 160, _ =>
        {
            var json = JsonSerializer.Serialize(new AgentResponse("test", true, Query()), AgentProtocol.JsonOptions);
            using var reader = new StringReader(json + "\r\n");
            using var doc = JsonDocument.Parse(read(reader, default).GetAwaiter().GetResult()!);
            var reply = doc.RootElement.GetProperty("data").Deserialize<RecentResourceHistoryResult>(AgentProtocol.JsonOptions)!;
            Assert.Equal(601, reply.Points.Count);
        });
    }

    private static void Shots(bool light)
    {
        ThemeService.Apply(light ? ThemePreference.Light : ThemePreference.Dark, persist: null);
        var cpu = Signal(601, 0, 1, light);
        var charts = new HostResourceCharts
        {
            Width = 1232, Background = (Brush)Application.Current.FindResource("Semantic.Brush.WindowBackground"),
            Foreground = (Brush)Application.Current.FindResource("Semantic.Brush.TextPrimary"),
            FontFamily = (FontFamily)Application.Current.FindResource("Semantic.Font.Interface"), FontSize = 13,
            DataContext = new
            {
                DashboardResourceCaption = "最近 5 分钟 · 500 ms" + (light ? " · 部分时段缺少采样" : ""),
                DashboardHealthWindowLabel = "实时", IsRealtimeWindow = true, DashboardResourceEnd = End,
                DashboardResourceDuration = TimeSpan.FromMinutes(5), DashboardResourceDataAt = End,
                DashboardResourceScaleKey = "host", IsResourceLoading = false, HasResourceCoverageWarning = light,
                HostResourceCpu = cpu, HostResourceCpuText = $"{cpu[^1].Value:0.0}%", HostLogicalProcessorsText = "16 个逻辑处理器",
                HostResourceMemory = cpu.Select(p => p with { Value = (14 + p.Value / 50) * (1L << 30) }).ToArray(),
                HostMemoryPercentText = $"{(14 + cpu[^1].Value / 50) / 32:P1}",
                MemoryUsageText = $"{14 + cpu[^1].Value / 50:0.0} GB / 32 GB",
                HostResourceDiskRead = Signal(601, 1, 1 << 20, light), HostResourceDiskWrite = Signal(601, 4, 1 << 19, light),
                HostDiskReadText = Rate(1, 1), HostDiskWriteText = Rate(4, .5),
                HostResourceReceive = Signal(601, 3, 1 << 18, light), HostResourceSend = Signal(601, 5, 1 << 17, light),
                HostReceiveText = Rate(3, .25), HostSendText = Rate(5, .125)
            }
        };
        charts.Measure(new Size(1232, double.PositiveInfinity));
        charts.Arrange(new Rect(charts.DesiredSize));
        charts.UpdateLayout();
        var bitmap = new RenderTargetBitmap(2464, (int)Math.Ceiling(charts.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(charts);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(Output!, light ? "light-gap.png" : "dark-live.png"));
        encoder.Save(file);

        static string Rate(double phase, double scale) => $"{Signal(601, phase, scale)[^1].Value:0.0} MB/s";
    }
}
