using System.Reflection;
using SystemAutorun.Core.Ipc;
using SystemAutorun.Core.Models;
using SystemAutorun.Core.Monitoring;

namespace SystemAutorun.Core.Tests;

public sealed class ResourcePipelineTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly string Instance = Guid.Empty.ToString("N");

    [Fact]
    public void PreciseProjectionAgreesWithLegacySelectionForMixedCaptureClocks()
    {
        var random = new Random(738);
        for (var trial = 0; trial < 80; trial++)
        {
            var frames = Enumerable.Range(0, 75).Select(i =>
            {
                var capture = trial % 2 == 0 ? i : random.Next(75);
                return new ResourceHistoryFrame(Start.AddSeconds(i), $"session-{i / 22}", [],
                    i % 6 == 0 ? null : new HostHistorySample(i % 7 == 0 ? double.NaN : i),
                    Start.AddMilliseconds(capture * 500));
            }).ToArray();
            var end = Start.AddSeconds(33);
            var query = new ResourceHistoryQuery(Start.AddSeconds(3), end, random.Next(1, 70),
                RemoteHostId: trial % 3 == 0 ? "remote" : null);
            var reference = ResourceHistoryProjection.ProjectRecent(frames, query, end);
            var actual = ResourceHistoryProjection.ProjectRecentPrecise(frames, query, end, 500, Instance);
            Assert.Equal(reference.RetainedFrom, actual.RetainedFrom);
            Assert.Equal(reference.LatestRecordAt, actual.LatestRecordAt);
            Assert.Equal(reference.Truncated, actual.Truncated);
            Assert.Equal(reference.Warning, actual.Warning);
            Assert.Equal(reference.Points.Count, actual.Points.Count);
            for (var i = 0; i < reference.Points.Count; i++)
            {
                var expected = reference.Points[i];
                if (i > 0 && (expected.ContinuityId is null || expected.ContinuityId != reference.Points[i - 1].ContinuityId
                    || (expected.At - reference.Points[i - 1].At).TotalMilliseconds > (query.RemoteHostId is null ? 750 : 15000)))
                { expected = expected with { BreakBefore = true }; }
                Assert.Equal(expected, actual.Points[i]);
            }
        }
    }

    [Fact]
    public void ReadersNeverMutateAnEarlierSnapshotAndClockResetInvalidatesIt()
    {
        var ring = new ResourceHistoryBuffer(maximumFrames: 2);
        var query = new ResourceHistoryQuery(Start, Start.AddSeconds(2));
        RecentResourceHistoryResult Read() => ring.QueryPrecise(query, query.To, 500, Instance);
        void Append(int ms, double cpu) => ring.Append(new(Start.AddMilliseconds(ms), "epoch", [], new HostHistorySample(cpu)));
        Append(0, 10);
        var first = Read();
        Append(500, 20);
        Assert.Equal(2, Read().Points.Count);
        Append(1000, 30);
        Assert.True(Read().Truncated);
        Assert.Equal(20, Read().Points[0].CpuPercent);
        Append(0, 40);
        var reset = Assert.Single(Read().Points);
        Assert.Equal(40, reset.CpuPercent);
        Assert.Equal(10, Assert.Single(first.Points).CpuPercent);
        Assert.NotEqual(first.Points[0].ContinuityId, reset.ContinuityId);
    }

    [Fact]
    public async Task FramingPreservesBoundariesEofAndCancellation()
    {
        var read = typeof(AgentClient).GetMethod("ReadResponseLineAsync", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<TextReader, CancellationToken, Task<string?>>>();
        async Task<string?> Frame(string text, CancellationToken token = default)
        {
            using var reader = new StringReader(text);
            return await read(reader, token);
        }
        var prefix = new string('中', 4095);
        Assert.Equal(prefix, await Frame(prefix + "\r\nignored"));
        Assert.Equal(prefix, await Frame(prefix + "\r\r\n"));
        Assert.Equal("a\rb\r", await Frame("a\rb\r"));
        Assert.Null(await Frame(""));
        Assert.Equal("", await Frame("\n"));
        var limit = new string('x', AgentProtocol.MaximumResponseCharacters);
        Assert.Equal(limit, await Frame(limit + "\n"));
        await Assert.ThrowsAsync<IOException>(() => Frame(limit + "x\n"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Frame(prefix, new CancellationToken(true)));
    }
}
