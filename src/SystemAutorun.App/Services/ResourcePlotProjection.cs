using SystemAutorun.App.Controls;
using SystemAutorun.Core.Models;

namespace SystemAutorun.App.Services;

internal sealed record ResourcePlotSeries(IReadOnlyList<PlotPoint> Cpu, IReadOnlyList<PlotPoint> Memory,
    IReadOnlyList<PlotPoint> DiskRead, IReadOnlyList<PlotPoint> DiskWrite,
    IReadOnlyList<PlotPoint> Receive, IReadOnlyList<PlotPoint> Send)
{
    internal static readonly ResourcePlotSeries Empty = new([], [], [], [], [], []);
    internal static ResourcePlotSeries From(ResourceHistoryResult result) => From(result.Source, result.From, result.To, result.Points,
        result.RemoteHostId is not null && result.Source == ResourceHistorySource.RecentSeconds
            ? TimeSpan.FromSeconds(15)
            : TimeSpan.FromSeconds(result.SourceIntervalSeconds * 1.5));
    internal static ResourcePlotSeries From(RecentResourceHistoryResult result, ResourcePlotSeries? prior = null) =>
        From(result.Source, result.From, result.To, result.Points,
            result.RemoteHostId is not null ? TimeSpan.FromSeconds(15) : TimeSpan.FromMilliseconds(result.SourceIntervalMilliseconds * 1.5), prior);

    private static ResourcePlotSeries From(ResourceHistorySource source, DateTimeOffset from, DateTimeOffset to,
        IReadOnlyList<ResourceHistoryPoint> points, TimeSpan maximumGap, ResourcePlotSeries? prior = null) => new(
        Project(source, from, to, points, point => point.CpuPercent, maximumGap, prior?.Cpu),
        Project(source, from, to, points, point => point.MemoryBytes, maximumGap, prior?.Memory),
        Project(source, from, to, points, point => point.DiskReadBytesPerSecond, maximumGap, prior?.DiskRead),
        Project(source, from, to, points, point => point.DiskWriteBytesPerSecond, maximumGap, prior?.DiskWrite),
        Project(source, from, to, points, point => point.NetworkReceiveBytesPerSecond, maximumGap, prior?.Receive),
        Project(source, from, to, points, point => point.NetworkSendBytesPerSecond, maximumGap, prior?.Send));

    private static PlotPoint[] Project(ResourceHistorySource source, DateTimeOffset windowFrom, DateTimeOffset windowTo,
        IReadOnlyList<ResourceHistoryPoint> points, Func<ResourceHistoryPoint, double?> value, TimeSpan maximumGap, IReadOnlyList<PlotPoint>? prior)
    {
        var cursor = 0;
        var output = new PlotPoint[points.Count]; string? previous = null; DateTimeOffset? previousAt = null;
        for (var index = 0; index < output.Length; index++)
        {
            var point = points[index];
            var hasSamples = point.SampleCount > 0;
            var metricValue = hasSamples ? value(point) : null;
            var boundary = !hasSamples || point.BreakBefore || point.ContinuityId is null || previous is null || previous != point.ContinuityId
                || source == ResourceHistorySource.RecentSeconds && previousAt is { } last && point.At - last > maximumGap;
            DateTimeOffset? from = null, to = null; var at = point.At;
            if (source == ResourceHistorySource.Durable)
            {
                var buckets = points.Count;
                var width = (windowTo - windowFrom).Ticks / (double)buckets;
                // Durable replies contain one entry per bucket, including unknown ones.
                // Use its ordinal: a truncated fractional-tick boundary must not slip into the preceding bucket.
                var bucket = index;
                from = windowFrom.AddTicks((long)(bucket * width));
                to = bucket == buckets - 1 ? windowTo : windowFrom.AddTicks((long)((bucket + 1) * width));
                at = from.Value + (to.Value - from.Value) / 2;
            }
            output[index] = ReuseOrCreate(at, metricValue, from, to, boundary);
            previous = hasSamples ? point.ContinuityId : null; previousAt = point.At;
        }
        return output;

        // Validated live windows overlap almost completely. Keep the old immutable sample only
        // if the time, value and gap semantics all still agree (especially at the new left edge).
        PlotPoint ReuseOrCreate(DateTimeOffset at, double? metric, DateTimeOffset? from, DateTimeOffset? to, bool boundary)
        {
            if (prior is PlotPoint[] samples)
            {
                while (cursor < samples.Length && samples[cursor].At < at) { cursor++; }
                if (cursor < samples.Length && samples[cursor].At.EqualsExact(at))
                {
                    var candidate = samples[cursor++];
                    if (candidate.Value == metric && candidate.From == from && candidate.To == to && candidate.BreakBefore == boundary)
                    { return candidate; }
                }
            }
            return new(at, metric, from, to, boundary);
        }
    }
}
