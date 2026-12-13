using System.IO.Compression;
using System.Text.Json;
using SystemAutorun.Core.Ipc;
using SystemAutorun.Core.Models;
using SystemAutorun.Core.Monitoring;

namespace SystemAutorun.Core.Tests;

public sealed partial class MonitoringHistoryStoreTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _historyOutput;
    public MonitoringHistoryStoreTests(Xunit.Abstractions.ITestOutputHelper output) => _historyOutput = output;

    [Fact]
    public async Task VariableThirtyTwoTaskDayFitsDefaultTierBudgetWithThirtyDaySummaryReserve()
    {
        using var fixture = new Fixture();
        fixture.Clock.Now = Start.AddDays(1);
        using var store = fixture.Open();
        var id = Guid.NewGuid().ToString("N");
        var rootId = AgentProtocol.ForRoot(fixture.Root).RootId;
        var random = new Random(61206);
        long rawBytes = 0;
        for (var hour = 0; hour < 24; hour++)
        {
            var at = Start.AddHours(hour);
            var frames = Enumerable.Range(0, 360).Select(step => new MonitoringHistoryFrame(1, rootId, id, at.AddSeconds(step * 10),
                Enumerable.Range(0, 32).Select(task => new TaskHistorySample(task == 0 ? "task" : $"service-{task}",
                    task == 0 ? Identity : task.ToString("x64"), ObservationHealth.Healthy,
                    random.NextDouble() * 100, random.NextInt64(100_000_000, 1_000_000_000), 32_000_000_000,
                    ResourceIdentity: task.ToString("x64"), DiskReadBytesPerSecond: random.NextDouble() * 10_000,
                    DiskWriteBytesPerSecond: random.NextDouble() * 10_000, NetworkReceiveBytesPerSecond: random.NextDouble() * 100_000,
                    NetworkSendBytesPerSecond: random.NextDouble() * 100_000)).ToArray(), 1,
                new HostHistorySample(random.NextDouble() * 100, random.NextInt64(1_000_000_000, 20_000_000_000), 32_000_000_000))).ToArray();
            var raw = EncodeFrames(frames); rawBytes += raw.Length;
            // Production segments are bounded to 4 MiB; split this realistic hour likewise.
            var segment = new List<MonitoringHistoryFrame>();
            var segmentBytes = 0;
            foreach (var frame in frames)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, AgentProtocol.JsonOptions).Length + 1;
                if (segmentBytes + bytes > 4 * 1024 * 1024)
                {
                    await WriteGzip(Path.Combine(store.DirectoryPath, $"history-v1-{at:yyyyMMddHH}-{Guid.NewGuid():N}.jsonl.gz"), EncodeFrames(segment));
                    segment.Clear(); segmentBytes = 0;
                }
                segment.Add(frame); segmentBytes += bytes;
            }
            await WriteGzip(Path.Combine(store.DirectoryPath, $"history-v1-{at:yyyyMMddHH}-{Guid.NewGuid():N}.jsonl.gz"), EncodeFrames(segment));
            await WriteGzip(Path.Combine(store.DirectoryPath, $"rollup-v1-{at:yyyyMMddHH}.json.gz"),
                JsonSerializer.SerializeToUtf8Bytes(MonitoringHistoryRollup.Build(rootId, at, [], true, frames), AgentProtocol.JsonOptions));
        }
        var gzipBytes = Directory.GetFiles(store.DirectoryPath, "history-v1-*.gz").Sum(path => new FileInfo(path).Length);
        var summaryBytes = Directory.GetFiles(store.DirectoryPath, "rollup-v1-*.gz").Sum(path => new FileInfo(path).Length);
        // 24h hot gzip + 30d cold summaries + an uncompressed active-hour allowance.
        var tierBudget = gzipBytes + summaryBytes * 30 + rawBytes / 24 + 4 * 1024 * 1024;
        _historyOutput.WriteLine($"32-task / 10s variable fixture: raw/day={rawBytes}; gzip/day={gzipBytes}; summary/day={summaryBytes}; 24h gzip + 30d summary + active reserve={tierBudget}; default={store.MaximumBytes} bytes.");
        Assert.True(tierBudget < store.MaximumBytes * 0.75, $"Tier budget lacks a 25% safety margin: {tierBudget} bytes.");
    }

    [Theory]
    [InlineData(24, 301, false)]
    [InlineData(168, 301, false)]
    [InlineData(360, 1000, false)]
    [InlineData(720, 1000, false)]
    [InlineData(720, 301, true)]
    public async Task DenseWindowsMergeLegacyJsonGzipAndColdSummariesWithoutArtificialGaps(int hours, int buckets, bool pressure)
    {
        using var fixture = new Fixture();
        fixture.Clock.Now = Start.AddHours(hours);
        var id = Guid.NewGuid().ToString("N");
        var rootId = AgentProtocol.ForRoot(fixture.Root).RootId;
        using var store = fixture.Open(pressure ? new MonitoringHistoryLimits(MaximumFiles: 800) : null);
        for (var hour = 0; hour < hours; hour++)
        {
            var at = Start.AddHours(hour);
            var frames = Enumerable.Range(0, 360).Select(step => new MonitoringHistoryFrame(1, rootId, id,
                at.AddSeconds(step * 10), [new TaskHistorySample("task", Identity, ObservationHealth.Healthy,
                    25, 100, 1000, ResourceIdentity: Identity)], 1, new HostHistorySample(30, 100, 1000))).ToArray();
            if (hour < hours - 2)
            {
                RollupSourceFile[] sources = [];
                if (pressure)
                {
                    var rawPath = Path.Combine(store.DirectoryPath, $"history-v1-{at:yyyyMMddHH}-{Guid.NewGuid():N}.jsonl");
                    await File.WriteAllBytesAsync(rawPath, EncodeFrames(frames));
                    sources = [new(Path.GetFileName(rawPath), new FileInfo(rawPath).Length, File.GetLastWriteTimeUtc(rawPath).Ticks)];
                }
                var rollup = MonitoringHistoryRollup.Build(rootId, at, sources, true, frames);
                await WriteGzip(Path.Combine(store.DirectoryPath, $"rollup-v1-{at:yyyyMMddHH}.json.gz"),
                    JsonSerializer.SerializeToUtf8Bytes(rollup, AgentProtocol.JsonOptions));
            }
            else
            {
                var bytes = EncodeFrames(frames);
                var path = Path.Combine(store.DirectoryPath, $"history-v1-{at:yyyyMMddHH}-{Guid.NewGuid():N}.jsonl");
                if (hour == hours - 2) { await WriteGzip(path + ".gz", bytes); }
                else { await File.WriteAllBytesAsync(path, bytes); }
            }
        }
        if (pressure)
        {
            await store.AppendAsync(fixture.Frame(hours * 3600, id) with { Host = new HostHistorySample(30, 100, 1000) });
            Assert.True(Directory.GetFiles(store.DirectoryPath, "history-v1-*").Length < 100);
            Assert.True(Directory.GetFiles(store.DirectoryPath, "history-v1-*").Length
                + Directory.GetFiles(store.DirectoryPath, "rollup-v1-*").Length <= 800);
        }
        var health = await store.QueryAsync(new("task", Identity, Start, fixture.Clock.Now, buckets), id);
        Assert.False(health.Truncated, health.Warning);
        Assert.Equal(hours * 3600d, health.HealthySeconds, 5);
        Assert.All(health.Buckets, bucket => Assert.Equal(100, bucket.CoveragePercent, 5));
        Assert.False(health.Coverage!.HasGaps);
        Assert.Equal(Start, health.Coverage.FirstRecordAt);
        Assert.Equal(pressure ? fixture.Clock.Now : fixture.Clock.Now.AddSeconds(-10), health.Coverage.LastRecordAt);
        Assert.True(health.Coverage.IsSummarized);
        var query = new ResourceHistoryQuery(Start, fixture.Clock.Now, buckets, Source: ResourceHistorySource.Durable);
        var resources = await store.QueryResourcesAsync(query, id);
        ResourceHistoryResponseValidator.Validate(resources, query);
        Assert.False(resources.Truncated, resources.Warning);
        Assert.False(resources.Coverage!.HasGaps);
        Assert.All(resources.Points, point => { Assert.True(point.SampleCount > 0); Assert.Equal(30, point.CpuPercent); });
        Assert.Equal(hours * 360 + (pressure ? 1 : 0), resources.Points.Sum(point => point.SampleCount));
    }

    [Fact]
    public async Task FilePressurePreservesSmallHourSummariesAcrossRestart()
    {
        using var fixture = new Fixture();
        fixture.Clock.Now = Start.AddHours(40);
        var id = Guid.NewGuid().ToString("N");
        var limits = new MonitoringHistoryLimits(128 * 1024, 64 * 1024, 4096, 48);
        string directory;
        using (var store = fixture.Open(limits))
        {
            directory = store.DirectoryPath;
            // Many small sealed hours stress the file quota (and used to get no rollup).
            for (var hour = 0; hour < 40; hour++)
            {
                await store.AppendAsync(fixture.Frame(hour * 3600, id));
                await store.AppendAsync(fixture.Frame(hour * 3600 + 10, id));
            }
            Assert.True(Directory.GetFiles(directory, "history-v1-*").Length < 40);
            Assert.Equal(39, Directory.GetFiles(directory, "rollup-v1-*").Length);
            Assert.True(Directory.GetFiles(directory).Where(path => Path.GetFileName(path).StartsWith("history-v1-")
                || Path.GetFileName(path).StartsWith("rollup-v1-")).Sum(path => new FileInfo(path).Length) <= limits.MaximumBytes);
            var result = await store.QueryAsync(new("task", Identity, Start, Start.AddHours(40), 301), id);
            Assert.False(result.Truncated, result.Warning);
            Assert.False(result.Coverage!.RetentionTruncated);
            Assert.Equal(800, result.HealthySeconds);
        }
        using (var restarted = fixture.Open(limits))
        {
            var result = await restarted.QueryAsync(new("task", Identity, Start, Start.AddHours(40), 301), id);
            Assert.False(result.Truncated, result.Warning);
            Assert.Equal(Start, result.Coverage!.FirstRecordAt);
            Assert.True(result.Coverage.HasGaps); // Sparse captures remain visibly unknown.
        }
    }

    [Fact]
    public async Task BytePressurePreservesAllSourcesOfAMultiSegmentHour()
    {
        using var fixture = new Fixture();
        fixture.Clock.Now = Start.AddHours(2);
        var id = Guid.NewGuid().ToString("N");
        using var store = fixture.Open(new MonitoringHistoryLimits(128 * 1024, 64 * 1024, 4096));
        var frames = Enumerable.Range(0, 360).Select(step => fixture.Frame(step * 10, id) with { EpochSequence = 1 }).ToArray();
        for (var index = 0; index < 3; index++)
        {
            var bytes = EncodeFrames(frames.Skip(index * 120).Take(120));
            Assert.True(bytes.Length < MonitoringHistoryStore.CompressionThresholdBytes);
            await File.WriteAllBytesAsync(Path.Combine(store.DirectoryPath, $"history-v1-{Start:yyyyMMddHH}-{Guid.NewGuid():N}.jsonl"), bytes);
        }
        await store.AppendAsync(fixture.Frame(3600, id));
        Assert.Empty(Directory.GetFiles(store.DirectoryPath, $"history-v1-{Start:yyyyMMddHH}-*"));
        var result = await store.QueryAsync(new("task", Identity, Start, Start.AddHours(1), 301), id);
        Assert.False(result.Truncated, result.Warning);
        Assert.False(result.Coverage!.RetentionTruncated);
        Assert.Equal(3600, result.HealthySeconds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptOrOversizedRollupWithoutRawReportsLossInsteadOfSilentSuccess(bool oversized)
    {
        using var fixture = new Fixture();
        fixture.Clock.Now = Start.AddDays(7);
        using var store = fixture.Open();
        var path = Path.Combine(store.DirectoryPath, $"rollup-v1-{Start:yyyyMMddHH}.json.gz");
        if (oversized) { await WriteGzip(path, new byte[8 * 1024 * 1024 + 1]); }
        else { await File.WriteAllBytesAsync(path, [0x1f, 0x8b, 0x08, 0xff]); }
        var health = await store.QueryAsync(new("task", Identity, Start, fixture.Clock.Now, 301), Guid.Empty.ToString("N"));
        Assert.True(health.Truncated);
        Assert.True(health.Coverage!.HasGaps);
        Assert.False(health.Coverage.RetentionTruncated);
        Assert.Contains("summary", health.Warning!);
        var resources = await store.QueryResourcesAsync(new(Start, fixture.Clock.Now, Source: ResourceHistorySource.Durable), Guid.Empty.ToString("N"));
        Assert.True(resources.Truncated);
        Assert.True(resources.Coverage!.HasGaps);
    }

    [Fact]
    public async Task InterruptedWholeHourPruneUsesFullSummaryEvenAtQueryBoundary()
    {
        using var fixture = new Fixture();
        fixture.Clock.Now = Start.AddHours(2);
        var id = Guid.NewGuid().ToString("N");
        using var store = fixture.Open();
        var frames = Enumerable.Range(0, 360).Select(step => fixture.Frame(step * 10, id) with { EpochSequence = 1 }).ToArray();
        var paths = new[] { 0, 1 }.Select(_ => Path.Combine(store.DirectoryPath, $"history-v1-{Start:yyyyMMddHH}-{Guid.NewGuid():N}.jsonl")).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        for (var i = 0; i < 2; i++) { await File.WriteAllBytesAsync(paths[i], EncodeFrames(frames.Skip(i * 180).Take(180))); }
        var sources = paths.Select(path => new RollupSourceFile(Path.GetFileName(path), new FileInfo(path).Length, File.GetLastWriteTimeUtc(path).Ticks)).ToArray();
        await WriteGzip(Path.Combine(store.DirectoryPath, $"rollup-v1-{Start:yyyyMMddHH}.json.gz"),
            JsonSerializer.SerializeToUtf8Bytes(MonitoringHistoryRollup.Build(frames[0].RootId, Start, sources, true, frames), AgentProtocol.JsonOptions));
        File.Delete(paths[0]); // Simulate a crash between source deletions.
        var result = await store.QueryAsync(new("task", Identity, Start, Start.AddHours(1), 301), Guid.Empty.ToString("N"));
        Assert.False(result.Truncated, result.Warning);
        Assert.Equal(3590, result.HealthySeconds); // Sealed, non-active epoch tail is unknown.
        Assert.Equal(Start, result.Coverage!.FirstRecordAt);
    }

    private static byte[] EncodeFrames(IEnumerable<MonitoringHistoryFrame> frames) =>
        System.Text.Encoding.UTF8.GetBytes(string.Concat(frames.Select(frame => JsonSerializer.Serialize(frame, AgentProtocol.JsonOptions) + "\n")));

    private static async Task WriteGzip(string path, byte[] bytes)
    {
        await using var file = File.Create(path);
        await using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        await gzip.WriteAsync(bytes);
    }

    [Fact]
    public async Task ColdPartialHourKeepsExactHealthGapsAndReportsEnclosingRecordBounds()
    {
        using var fixture = new Fixture();
        fixture.Clock.Now = Start.AddHours(1);
        var id = Guid.NewGuid().ToString("N");
        using var store = fixture.Open();
        var frames = new[] { 0, 10, 300, 310 }.Select(second => fixture.Frame(second, id) with
        { EpochSequence = 1, Host = new HostHistorySample(20, 100, 1000) }).ToArray();
        await WriteGzip(Path.Combine(store.DirectoryPath, $"rollup-v1-{Start:yyyyMMddHH}.json.gz"),
            JsonSerializer.SerializeToUtf8Bytes(MonitoringHistoryRollup.Build(frames[0].RootId, Start, [], true, frames), AgentProtocol.JsonOptions));
        var query = new MonitoringHistoryQuery("task", Identity, Start.AddSeconds(150), Start.AddSeconds(450), 10);
        var result = await store.QueryAsync(query, id);
        Assert.Equal(20, result.HealthySeconds);
        Assert.Equal(280, result.UnknownSeconds);
        Assert.All(result.Buckets.Take(5), bucket => Assert.Equal(0, bucket.HealthySeconds));
        Assert.True(result.Coverage!.HasGaps);
        Assert.False(result.Coverage.BoundsAreExact);
        Assert.Equal(Start, result.Coverage.FirstRecordAt);
        var resourceQuery = new ResourceHistoryQuery(query.From, query.To, 10, Source: ResourceHistorySource.Durable);
        ResourceHistoryResponseValidator.Validate(await store.QueryResourcesAsync(resourceQuery, id), resourceQuery);
    }

    [Fact]
    public async Task RollingThirtyDayCutoffKeepsItsPartiallyOverlappingOldestHour()
    {
        using var fixture = new Fixture();
        fixture.Clock.Now = Start.AddDays(30).AddMinutes(30);
        var id = Guid.NewGuid().ToString("N");
        using var store = fixture.Open();
        var frames = Enumerable.Range(0, 360).Select(step => fixture.Frame(step * 10, id) with { EpochSequence = 1 }).ToArray();
        var path = Path.Combine(store.DirectoryPath, $"history-v1-{Start:yyyyMMddHH}-{Guid.NewGuid():N}.jsonl.gz");
        await WriteGzip(path, EncodeFrames(frames));
        await store.AppendAsync(fixture.Frame(30 * 86400 + 1800, id));
        Assert.True(File.Exists(path));
        var result = await store.QueryAsync(new("task", Identity, Start.AddMinutes(30), fixture.Clock.Now, 301), id);
        Assert.False(result.Truncated, result.Warning);
        Assert.True(result.HealthySeconds >= 1790);
    }

    [Fact]
    public async Task ResourceSummaryNeverSpreadsCapturesAcrossAnInternalSamplingGap()
    {
        using var fixture = new Fixture();
        fixture.Clock.Now = Start.AddHours(1);
        var id = Guid.NewGuid().ToString("N");
        using var store = fixture.Open();
        var frames = new[] { 0, 10, 290 }.Select(second => fixture.Frame(second, id) with
        { EpochSequence = 1, Host = new HostHistorySample(20, 100, 1000) }).ToArray();
        await WriteGzip(Path.Combine(store.DirectoryPath, $"rollup-v1-{Start:yyyyMMddHH}.json.gz"),
            JsonSerializer.SerializeToUtf8Bytes(MonitoringHistoryRollup.Build(frames[0].RootId, Start, [], true, frames), AgentProtocol.JsonOptions));
        var query = new ResourceHistoryQuery(Start.AddSeconds(100), Start.AddSeconds(200), 10, Source: ResourceHistorySource.Durable);
        var resources = await store.QueryResourcesAsync(query, id);
        ResourceHistoryResponseValidator.Validate(resources, query);
        Assert.True(resources.Coverage!.HasGaps);
        Assert.All(resources.Points, point => { Assert.Equal(0, point.SampleCount); Assert.Null(point.CpuPercent); });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyV1WithoutOptionalFieldsSurvivesMigrationAndRemainsQueryable(bool compressed)
    {
        using var fixture = new Fixture();
        fixture.Clock.Now = Start.AddDays(1);
        var id = Guid.NewGuid().ToString("N");
        var rootId = AgentProtocol.ForRoot(fixture.Root).RootId;
        using var store = fixture.Open();
        var lines = new[] { 0, 10 }.Select(second => JsonSerializer.Serialize(new
        {
            schemaVersion = 1, rootId, agentInstanceId = id, observedAt = Start.AddSeconds(second),
            tasks = new[] { new { taskName = "task", taskIdentity = Identity, health = "healthy", cpuPercent = 25, workingSetBytes = 100, physicalMemoryBytes = 1000 } },
        }, AgentProtocol.JsonOptions) + "\n");
        var bytes = System.Text.Encoding.UTF8.GetBytes(string.Concat(lines));
        var path = Path.Combine(store.DirectoryPath, $"history-v1-{Start:yyyyMMddHH}-{Guid.NewGuid():N}.jsonl");
        if (compressed) { await WriteGzip(path + ".gz", bytes); }
        else { await File.WriteAllBytesAsync(path, bytes); }
        var query = new MonitoringHistoryQuery("task", Identity, Start, fixture.Clock.Now, 301);
        Assert.Equal(10, (await store.QueryAsync(query, id)).HealthySeconds);
        await store.AppendAsync(fixture.Frame(86400, id)); // Migrate legacy sealed hour to a summary.
        Assert.Single(Directory.GetFiles(store.DirectoryPath, "rollup-v1-*.json.gz"));
        File.Delete(compressed ? path + ".gz" : path); // Verify the migrated summary independently.
        var migrated = await store.QueryAsync(query, id);
        Assert.False(migrated.Truncated, migrated.Warning);
        Assert.Equal(10, migrated.HealthySeconds);
        Assert.True(migrated.Coverage!.IsSummarized);
        var resourceQuery = new ResourceHistoryQuery(Start, fixture.Clock.Now, 301, "task", Identity, ResourceHistorySource.Durable);
        var resources = await store.QueryResourcesAsync(resourceQuery, id);
        Assert.Contains(resources.Points, point => point.CpuPercent == 25);
        Assert.False(resources.Truncated, resources.Warning);
    }
}
