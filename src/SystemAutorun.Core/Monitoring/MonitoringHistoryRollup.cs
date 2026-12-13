using System.Globalization;
using SystemAutorun.Core.Models;

namespace SystemAutorun.Core.Monitoring;

internal sealed record RollupSourceFile(string Name, long Length, long LastWriteUtcTicks = 0);

internal sealed record RollupMetricAggregate(double Sum, int Count);

internal sealed record RollupResourceSlot(
    int SlotIndex,
    DateTimeOffset FirstAt,
    DateTimeOffset LastAt,
    string? ContinuityId,
    bool Boundary,
    int SampleCount,
    bool HasUnknownOnly = false,
    RollupMetricAggregate? Cpu = null,
    RollupMetricAggregate? Memory = null,
    RollupMetricAggregate? DiskRead = null,
    RollupMetricAggregate? DiskWrite = null,
    RollupMetricAggregate? NetRecv = null,
    RollupMetricAggregate? NetSend = null);

internal sealed record RollupRemoteHost(
    string HostId,
    string HostIdentity,
    IReadOnlyList<RollupResourceSlot> Slots);

internal sealed record RollupTaskHealthSlot(
    int SlotIndex,
    double HealthySeconds,
    double FaultSeconds,
    double CpuWeighted,
    double CpuSeconds,
    double MemoryPctWeighted,
    double MemoryPctSeconds,
    double WorkingSetWeighted,
    double WorkingSetSeconds);

internal sealed record RollupTaskTail(
    DateTimeOffset At,
    string InstanceId,
    ObservationHealth Health,
    DateTimeOffset? ValidUntil = null,
    double? CpuPercent = null,
    long? WorkingSetBytes = null,
    long? PhysicalMemoryBytes = null);

internal sealed record RollupTask(
    string TaskName,
    string TaskIdentity,
    DateTimeOffset? FirstObservedAt,
    DateTimeOffset? LastObservedAt,
    IReadOnlyList<HealthHistoryInterval> Intervals,
    IReadOnlyList<RollupTaskHealthSlot> HealthSlots,
    RollupTaskTail? Tail,
    IReadOnlyList<RollupResourceSlot> ResourceSlots);

internal sealed record HourlyRollup(
    int SchemaVersion,
    string RootId,
    DateTimeOffset HourUtc,
    IReadOnlyList<RollupSourceFile> SourceFiles,
    bool Valid,
    long MinEpoch,
    long MaxEpoch,
    DateTimeOffset? FirstFrameAt,
    string? FirstFrameInstanceId,
    DateTimeOffset? LastFrameAt,
    IReadOnlyList<RollupResourceSlot> HostSlots,
    IReadOnlyList<RollupRemoteHost> RemoteHosts,
    IReadOnlyList<RollupTask> Tasks);

internal static class MonitoringHistoryRollup
{
    internal const int CurrentSchemaVersion = 1;
    internal const int SlotMinutes = 5;
    internal const int SlotsPerHour = 60 / SlotMinutes;
    internal static readonly TimeSpan SlotDuration = TimeSpan.FromMinutes(SlotMinutes);
    private static readonly TimeSpan MaximumContinuousGap = TimeSpan.FromSeconds(15);

    internal static HourlyRollup Build(
        string rootId,
        DateTimeOffset hourUtc,
        IReadOnlyList<RollupSourceFile> sourceFiles,
        bool valid,
        IReadOnlyList<MonitoringHistoryFrame> rawFrames)
    {
        var hourStart = new DateTimeOffset(hourUtc.UtcDateTime.Year, hourUtc.UtcDateTime.Month, hourUtc.UtcDateTime.Day,
            hourUtc.UtcDateTime.Hour, 0, 0, TimeSpan.Zero);
        var hourEnd = hourStart.AddHours(1);

        var ordered = rawFrames
            .Where(frame => frame.SchemaVersion == 1 && frame.ObservedAt >= hourStart && frame.ObservedAt < hourEnd)
            .OrderBy(frame => frame.EpochSequence)
            .ThenBy(frame => frame.ObservedAt)
            .ToArray();

        if (ordered.Length == 0)
        {
            return new HourlyRollup(CurrentSchemaVersion, rootId, hourStart, sourceFiles, valid,
                0, 0, null, null, null, [], [], []);
        }

        var minEpoch = long.MaxValue;
        var maxEpoch = long.MinValue;
        foreach (var frame in ordered)
        {
            if (frame.EpochSequence < minEpoch) { minEpoch = frame.EpochSequence; }
            if (frame.EpochSequence > maxEpoch) { maxEpoch = frame.EpochSequence; }
        }

        // Higher epochs win equal timestamps, matching ReadPageAsync + Projection deduplication.
        var deduped = ordered
            .GroupBy(frame => frame.ObservedAt)
            .Select(group => group.Last())
            .OrderBy(frame => frame.ObservedAt)
            .ToArray();

        var firstFrame = deduped[0];
        var lastFrame = deduped[^1];
        var firstInstanceKey = InstanceKey(firstFrame);

        var hostPoints = new RawResourcePoint[deduped.Length];
        for (var i = 0; i < deduped.Length; i++)
        {
            var frame = deduped[i];
            hostPoints[i] = ToHostPoint(frame.ObservedAt, InstanceKey(frame), frame.Host);
        }
        var hostSlots = BuildResourceSlots(hourStart, hostPoints);

        // Remote hosts keyed by (HostId case-insensitive, HostIdentity ordinal).
        var remoteKeys = new Dictionary<(string HostId, string HostIdentity), string>(RemoteKeyComparer.Instance);
        foreach (var frame in deduped)
        {
            if (frame.RemoteHosts is not { Count: > 0 } remotes) { continue; }
            foreach (var remote in remotes)
            {
                var key = (remote.HostId, remote.HostIdentity);
                remoteKeys.TryAdd(key, remote.HostId);
            }
        }

        var remoteRollups = new List<RollupRemoteHost>(remoteKeys.Count);
        foreach (var kv in remoteKeys)
        {
            var (hostId, hostIdentity) = kv.Key;
            var points = new RawResourcePoint[deduped.Length];
            for (var i = 0; i < deduped.Length; i++)
            {
                var frame = deduped[i];
                var match = frame.RemoteHosts?.FirstOrDefault(item =>
                    string.Equals(item.HostId, hostId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(item.HostIdentity, hostIdentity, StringComparison.Ordinal));
                points[i] = match?.Host is null
                    ? RawResourcePoint.Unknown(frame.ObservedAt)
                    : ToHostPoint(frame.ObservedAt, $"{InstanceKey(frame)}:{match.HostIdentity}:{match.SessionEpoch}", match.Host);
            }
            var slots = BuildResourceSlots(hourStart, points);
            if (slots.Count > 0)
            {
                remoteRollups.Add(new RollupRemoteHost(kv.Value, hostIdentity, slots));
            }
        }

        // Tasks keyed by (TaskName case-insensitive, TaskIdentity ordinal).
        var taskKeys = new Dictionary<(string TaskName, string TaskIdentity), string>(TaskKeyComparer.Instance);
        foreach (var frame in deduped)
        {
            if (frame.Tasks is not { Count: > 0 } tasks) { continue; }
            foreach (var task in tasks)
            {
                if (task is null) { continue; }
                taskKeys.TryAdd((task.TaskName, task.TaskIdentity), task.TaskName);
            }
        }

        var taskRollups = new List<RollupTask>(taskKeys.Count);
        foreach (var kv in taskKeys)
        {
            var (taskNameKey, taskIdentity) = kv.Key;
            var canonicalName = kv.Value;
            taskRollups.Add(BuildTaskRollup(hourStart, canonicalName, taskIdentity, deduped));
        }

        return new HourlyRollup(
            CurrentSchemaVersion,
            rootId,
            hourStart,
            sourceFiles,
            valid,
            minEpoch,
            maxEpoch,
            firstFrame.ObservedAt,
            firstInstanceKey,
            lastFrame.ObservedAt,
            hostSlots,
            remoteRollups,
            taskRollups);
    }

    internal static MonitoringHistoryResult ProjectHealth(
        IReadOnlyList<HourHealthContribution> hours,
        MonitoringHistoryQuery query,
        DateTimeOffset asOf,
        string activeInstanceId,
        bool truncated,
        string? warning)
    {
        MonitoringHistoryProjection.ValidateQuery(query, asOf);

        var orderedHours = hours.OrderBy(h => h.HourUtc).ToArray();
        var intervals = new List<HealthHistoryInterval>();
        var slotContributions = new List<HealthTimeSlice>();
        DateTimeOffset? latestRecordAt = null;
        DateTimeOffset? retainedFrom = null;

        for (var h = 0; h < orderedHours.Length; h++)
        {
            var contribution = orderedHours[h];
            DateTimeOffset? nextFrameAt = null;
            string? nextFrameInstanceId = null;
            for (var n = h + 1; n < orderedHours.Length; n++)
            {
                if (orderedHours[n].FirstFrameAt is { } firstAt)
                {
                    nextFrameAt = firstAt;
                    nextFrameInstanceId = orderedHours[n].FirstFrameInstanceId;
                    break;
                }
            }

            if (contribution.LastObservedAt is { } last && last <= query.To
                && (latestRecordAt is null || last > latestRecordAt))
            {
                latestRecordAt = last;
            }
            if (contribution.FirstObservedAt is { } first && first <= query.To && first >= query.From
                && (retainedFrom is null || first < retainedFrom))
            {
                retainedFrom = first;
            }

            foreach (var interval in contribution.Intervals)
            {
                var start = Max(query.From, interval.From);
                var end = Min(query.To, interval.To);
                if (end <= start) { continue; }
                AddMergedInterval(intervals, start, end, interval.Health);
                if (retainedFrom is null || start < retainedFrom) { retainedFrom = start; }
            }

            foreach (var slice in contribution.Slices)
            {
                if (slice.To <= query.From || slice.From >= query.To) { continue; }
                slotContributions.Add(slice);
                if ((slice.HealthySeconds > 0 || slice.FaultSeconds > 0 || slice.CpuSeconds > 0 || slice.WorkingSetSeconds > 0))
                {
                    var clippedStart = Max(query.From, slice.From);
                    if (retainedFrom is null || clippedStart < retainedFrom) { retainedFrom = clippedStart; }
                }
            }

            if (contribution.Tail is { } tail)
            {
                var end = tail.At;
                if (nextFrameAt is { } nextAt && string.Equals(nextFrameInstanceId, tail.InstanceId, StringComparison.Ordinal))
                {
                    end = Min(nextAt, tail.At + MonitoringHistoryProjection.SamplingInterval);
                }
                else if (nextFrameAt is null && string.Equals(tail.InstanceId, activeInstanceId, StringComparison.Ordinal))
                {
                    end = Min(query.To, tail.At + MonitoringHistoryProjection.SamplingInterval);
                }
                if (tail.ValidUntil is { } validUntil) { end = Min(end, validUntil); }
                var start = Max(query.From, tail.At);
                end = Min(query.To, end);
                if (end > start)
                {
                    var seconds = (end - start).TotalSeconds;
                    if (tail.Health is ObservationHealth.Healthy or ObservationHealth.Fault)
                    {
                        AddMergedInterval(intervals, start, end, tail.Health);
                    }
                    var healthy = tail.Health == ObservationHealth.Healthy ? seconds : 0;
                    var fault = tail.Health == ObservationHealth.Fault ? seconds : 0;
                    double cpuW = 0, cpuS = 0, memW = 0, memS = 0, wsW = 0, wsS = 0;
                    if (tail.CpuPercent is { } cpu && double.IsFinite(cpu) && cpu is >= 0 and <= 100)
                    {
                        cpuW = cpu * seconds; cpuS = seconds;
                    }
                    if (tail.WorkingSetBytes is { } working && working >= 0)
                    {
                        wsW = working * seconds; wsS = seconds;
                        if (tail.PhysicalMemoryBytes is { } physical && physical > 0)
                        {
                            memW = working * 100d / physical * seconds; memS = seconds;
                        }
                    }
                    slotContributions.Add(new HealthTimeSlice(start, end, healthy, fault, cpuW, cpuS, memW, memS, wsW, wsS));
                    if (healthy > 0 || fault > 0 || cpuS > 0 || wsS > 0)
                    {
                        if (retainedFrom is null || start < retainedFrom) { retainedFrom = start; }
                    }
                }
            }
        }

        var completeIntervals = intervals.ToArray();
        if (intervals.Count > MonitoringHistoryProjection.MaximumIntervals)
        {
            intervals = intervals.TakeLast(MonitoringHistoryProjection.MaximumIntervals).ToList();
            truncated = true;
            warning = "Timeline interval limit reached; older unreturned intervals must be rendered unknown.";
        }

        slotContributions.Sort((a, b) => a.From.CompareTo(b.From));

        // Health intervals preserve exact known/unknown boundaries; five-minute metric
        // averages must never spread health coverage across an unobserved part of a slot.
        var total = AggregateSlices(slotContributions, 0, slotContributions.Count, query.From, query.To, completeIntervals);
        var buckets = new List<MonitoringHistoryBucket>(query.BucketCount);
        var bucketTicks = Math.Max(1L, ((query.To - query.From).Ticks + query.BucketCount - 1) / query.BucketCount);
        var cursor = 0;
        for (var start = query.From; start < query.To;)
        {
            var end = Min(query.To, start + TimeSpan.FromTicks(Math.Min(bucketTicks, (query.To - start).Ticks)));
            while (cursor < slotContributions.Count && slotContributions[cursor].To <= start) { cursor++; }
            var endExclusive = cursor;
            while (endExclusive < slotContributions.Count && slotContributions[endExclusive].From < end) { endExclusive++; }
            buckets.Add(AggregateSlices(slotContributions, cursor, endExclusive, start, end, completeIntervals));
            start = end;
        }

        var gaps = total.UnknownSeconds > 0.001 || truncated;
        var summarized = hours.Any(hour => hour.IsSummarized);
        var recordedHours = hours.Where(hour => hour.HourUtc <= query.To && hour.HourUtc.AddHours(1) > query.From
            && hour.FirstObservedAt <= query.To).ToArray();
        var firstRecord = recordedHours.Select(hour => hour.FirstObservedAt).DefaultIfEmpty().Min();
        var lastRecord = recordedHours.Select(hour => hour.LastObservedAt).DefaultIfEmpty().Max();
        return new MonitoringHistoryResult(1, query.TaskName, query.TaskIdentity, query.From, query.To,
            latestRecordAt, retainedFrom,
            total.HealthySeconds, total.FaultSeconds, total.UnknownSeconds, total.AvailabilityPercent,
            total.CoveragePercent, intervals, buckets, truncated, warning,
            new HistoryCoverage(firstRecord, lastRecord, gaps, false, summarized, summarized ? SlotMinutes * 60 : 10,
                warning ?? (gaps ? "Requested window contains unknown or unrecorded time." : null),
                !(firstRecord < query.From || lastRecord > query.To)));
    }

    internal static HourHealthContribution FromRawFramesForHealth(
        DateTimeOffset hourUtc,
        IReadOnlyList<MonitoringHistoryFrame> frames,
        MonitoringHistoryQuery query)
    {
        var deduped = frames
            .Where(frame => frame.SchemaVersion == 1 && frame.ObservedAt >= query.From - MonitoringHistoryProjection.SamplingInterval && frame.ObservedAt <= query.To)
            .OrderBy(frame => frame.EpochSequence)
            .ThenBy(frame => frame.ObservedAt)
            .GroupBy(frame => frame.ObservedAt)
            .Select(group => group.Last())
            .OrderBy(frame => frame.ObservedAt)
            .ToArray();

        if (deduped.Length == 0)
        {
            return new HourHealthContribution(hourUtc, null, null, null, null, [], [], null);
        }

        var firstFrameAt = deduped[0].ObservedAt;
        var firstInstanceId = deduped[0].AgentInstanceId;
        var intervals = new List<HealthHistoryInterval>();
        var slices = new List<HealthTimeSlice>();
        DateTimeOffset? firstObserved = null;
        DateTimeOffset? lastObserved = null;

        for (var i = 0; i < deduped.Length; i++)
        {
            var frame = deduped[i];
            var sample = (frame.Tasks ?? []).LastOrDefault(task => task is not null
                && string.Equals(task.TaskName, query.TaskName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(task.TaskIdentity, query.TaskIdentity, StringComparison.Ordinal))
                ?? new TaskHistorySample(query.TaskName, query.TaskIdentity, ObservationHealth.Unknown);

            if (frame.ObservedAt >= query.From && frame.ObservedAt <= query.To
                && (frame.Tasks ?? []).Any(task => task is not null && task.TaskName.Equals(query.TaskName, StringComparison.OrdinalIgnoreCase)
                    && task.TaskIdentity == query.TaskIdentity))
            {
                firstObserved ??= frame.ObservedAt;
                lastObserved = frame.ObservedAt;
            }

            if (i == deduped.Length - 1)
            {
                var tail = new RollupTaskTail(frame.ObservedAt, frame.AgentInstanceId, sample.Health, sample.ValidUntil,
                    sample.CpuPercent, sample.WorkingSetBytes, sample.PhysicalMemoryBytes);
                return new HourHealthContribution(hourUtc, firstFrameAt, firstInstanceId, firstObserved, lastObserved, intervals, slices, tail);
            }

            var next = deduped[i + 1];
            var end = frame.ObservedAt;
            if (string.Equals(next.AgentInstanceId, frame.AgentInstanceId, StringComparison.Ordinal))
            {
                end = Min(next.ObservedAt, frame.ObservedAt + MonitoringHistoryProjection.SamplingInterval);
            }
            if (sample.ValidUntil is { } validUntil) { end = Min(end, validUntil); }
            var start = frame.ObservedAt;
            if (end <= start) { continue; }
            var seconds = (end - start).TotalSeconds;
            if (sample.Health is ObservationHealth.Healthy or ObservationHealth.Fault)
            {
                AddMergedInterval(intervals, start, end, sample.Health);
            }
            var healthy = sample.Health == ObservationHealth.Healthy ? seconds : 0;
            var fault = sample.Health == ObservationHealth.Fault ? seconds : 0;
            double cpuW = 0, cpuS = 0, memW = 0, memS = 0, wsW = 0, wsS = 0;
            if (sample.CpuPercent is { } cpu && double.IsFinite(cpu) && cpu is >= 0 and <= 100)
            {
                cpuW = cpu * seconds; cpuS = seconds;
            }
            if (sample.WorkingSetBytes is { } working && working >= 0)
            {
                wsW = working * seconds; wsS = seconds;
                if (sample.PhysicalMemoryBytes is { } physical && physical > 0)
                {
                    memW = working * 100d / physical * seconds; memS = seconds;
                }
            }
            slices.Add(new HealthTimeSlice(start, end, healthy, fault, cpuW, cpuS, memW, memS, wsW, wsS));
        }

        return new HourHealthContribution(hourUtc, firstFrameAt, firstInstanceId, firstObserved, lastObserved, intervals, slices, null);
    }

    internal static HourHealthContribution FromRollupForHealth(HourlyRollup rollup, MonitoringHistoryQuery query)
    {
        var task = rollup.Tasks.FirstOrDefault(item =>
            string.Equals(item.TaskName, query.TaskName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.TaskIdentity, query.TaskIdentity, StringComparison.Ordinal));
        if (task is null)
        {
            return new HourHealthContribution(rollup.HourUtc, rollup.FirstFrameAt, rollup.FirstFrameInstanceId, null, null, [], [], null, true);
        }

        var slices = new List<HealthTimeSlice>(task.HealthSlots.Count);
        foreach (var slot in task.HealthSlots)
        {
            var from = rollup.HourUtc.AddMinutes(slot.SlotIndex * SlotMinutes);
            var to = from + SlotDuration;
            slices.Add(new HealthTimeSlice(from, to, slot.HealthySeconds, slot.FaultSeconds,
                slot.CpuWeighted, slot.CpuSeconds, slot.MemoryPctWeighted, slot.MemoryPctSeconds,
                slot.WorkingSetWeighted, slot.WorkingSetSeconds));
        }

        return new HourHealthContribution(rollup.HourUtc, rollup.FirstFrameAt, rollup.FirstFrameInstanceId,
            task.FirstObservedAt, task.LastObservedAt, task.Intervals, slices, task.Tail, true);
    }

    internal static IReadOnlyList<RollupResourceSlot> FromRawFramesForResources(
        IReadOnlyList<MonitoringHistoryFrame> frames,
        ResourceHistoryQuery query,
        string? remoteHostIdentity)
    {
        var deduped = frames
            .Where(frame => frame.SchemaVersion == 1 && frame.ObservedAt <= query.To)
            .OrderBy(frame => frame.EpochSequence)
            .ThenBy(frame => frame.ObservedAt)
            .GroupBy(frame => frame.ObservedAt)
            .Select(group => group.Last())
            .OrderBy(frame => frame.ObservedAt)
            .ToArray();

        if (deduped.Length == 0) { return []; }

        var slots = new List<RollupResourceSlot>(deduped.Length);
        foreach (var frame in deduped)
        {
            var point = ToDurableRawPoint(frame, query, remoteHostIdentity);
            if (!point.IsKnown)
            {
                slots.Add(new RollupResourceSlot(0, point.At, point.At, null, true, 0, HasUnknownOnly: true));
            }
            else
            {
                slots.Add(new RollupResourceSlot(
                    0,
                    point.At,
                    point.At,
                    point.ContinuityId,
                    point.ContinuityId is null,
                    1,
                    HasUnknownOnly: false,
                    point.Cpu is { } c ? new(c, 1) : null,
                    point.Memory is { } m ? new(m, 1) : null,
                    point.DiskRead is { } dr ? new(dr, 1) : null,
                    point.DiskWrite is { } dw ? new(dw, 1) : null,
                    point.NetRecv is { } nr ? new(nr, 1) : null,
                    point.NetSend is { } ns ? new(ns, 1) : null));
            }
        }
        return slots;
    }

    internal static IReadOnlyList<RollupResourceSlot> FromRollupForResources(
        HourlyRollup rollup,
        ResourceHistoryQuery query,
        string? remoteHostIdentity)
    {
        if (query.RemoteHostId is not null)
        {
            var remote = rollup.RemoteHosts.FirstOrDefault(item =>
                string.Equals(item.HostId, query.RemoteHostId, StringComparison.OrdinalIgnoreCase)
                && (remoteHostIdentity is null || string.Equals(item.HostIdentity, remoteHostIdentity, StringComparison.Ordinal)));
            return remote?.Slots ?? [];
        }
        if (query.TaskName is null)
        {
            return rollup.HostSlots;
        }
        var task = rollup.Tasks.FirstOrDefault(item =>
            string.Equals(item.TaskName, query.TaskName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.TaskIdentity, query.TaskIdentity, StringComparison.Ordinal));
        return task?.ResourceSlots ?? [];
    }

    internal static ResourceHistoryResult ProjectResources(
        IEnumerable<RollupResourceSlot> allSlots,
        ResourceHistoryQuery query,
        DateTimeOffset asOf,
        bool truncated,
        string? warning)
    {
        ResourceHistoryProjection.ValidateQuery(query, asOf);
        const int cadence = 10;

        var ordered = allSlots
            .Where(slot => slot.FirstAt <= query.To && slot.LastAt >= query.From)
            .OrderBy(slot => slot.FirstAt)
            .ThenBy(slot => slot.LastAt)
            .ToArray();

        DateTimeOffset? retainedFrom = null;
        DateTimeOffset? latestRecordAt = null;
        foreach (var slot in ordered)
        {
            if (slot.HasUnknownOnly || slot.SampleCount <= 0) { continue; }
            if (retainedFrom is null || slot.FirstAt < retainedFrom) { retainedFrom = slot.FirstAt; }
            if (latestRecordAt is null || slot.LastAt > latestRecordAt) { latestRecordAt = slot.LastAt; }
        }

        var buckets = Math.Min(query.BucketCount, Math.Max(1, (int)Math.Ceiling((query.To - query.From).TotalSeconds / cadence)));
        var width = (query.To - query.From).Ticks / (double)buckets;
        var bucketSeconds = width / TimeSpan.TicksPerSecond;

        var grouped = new Dictionary<int, List<RollupResourceSlot>>();
        foreach (var slot in ordered)
        {
            var firstBucket = Math.Clamp((int)((slot.FirstAt - query.From).Ticks / width), 0, buckets - 1);
            var lastBucket = Math.Clamp((int)((slot.LastAt - query.From).Ticks / width), 0, buckets - 1);
            for (var bucketIdx = firstBucket; bucketIdx <= lastBucket; bucketIdx++)
            {
                var start = query.From.AddTicks((long)(bucketIdx * width));
                var end = bucketIdx == buckets - 1 ? query.To : query.From.AddTicks((long)((bucketIdx + 1) * width));
                var part = SliceResourceSlot(slot, start, end, bucketIdx == buckets - 1);
                if (part is null) { continue; }
                if (!grouped.TryGetValue(bucketIdx, out var list)) { list = []; grouped[bucketIdx] = list; }
                list.Add(part);
            }
        }

        var result = new List<ResourceHistoryPoint>(buckets);
        RollupResourceSlot? previousKnown = null;
        DateTimeOffset? previousEmittedAt = null;

        for (var index = 0; index < buckets; index++)
        {
            var bucketFrom = query.From.AddTicks((long)(index * width));
            var bucketTo = index == buckets - 1 ? query.To : query.From.AddTicks((long)((index + 1) * width));
            var mid = query.From.AddTicks((long)((index + 0.5) * width));
            if (mid < bucketFrom) { mid = bucketFrom; }
            if (mid > bucketTo) { mid = bucketTo; }
            if (previousEmittedAt is { } prevMid && mid <= prevMid)
            {
                mid = prevMid.AddTicks(1) <= bucketTo ? prevMid.AddTicks(1) : bucketTo;
            }

            if (!grouped.TryGetValue(index, out var list) || list.Count == 0)
            {
                result.Add(new ResourceHistoryPoint(mid, null, SampleCount: 0, BreakBefore: true));
                previousKnown = null;
                previousEmittedAt = mid;
                continue;
            }

            var hasAnyUnknown = false;
            var knownCount = 0;
            var totalSamples = 0;
            double cpuSum = 0, memSum = 0, drSum = 0, dwSum = 0, nrSum = 0, nsSum = 0;
            int cpuCnt = 0, memCnt = 0, drCnt = 0, dwCnt = 0, nrCnt = 0, nsCnt = 0;
            var boundary = false;
            string? singleContinuity = null;
            var continuitySet = false;
            RollupResourceSlot? firstKnown = null;
            RollupResourceSlot? lastKnown = null;
            RollupResourceSlot? prevInBucket = null;

            foreach (var slot in list)
            {
                if (slot.HasUnknownOnly || slot.SampleCount <= 0)
                {
                    hasAnyUnknown = true;
                    boundary = true;
                    continue;
                }

                knownCount++;
                firstKnown ??= slot;
                if (prevInBucket is not null && slot.FirstAt - prevInBucket.LastAt > MaximumContinuousGap)
                {
                    boundary = true;
                }
                if (slot.Boundary || slot.ContinuityId is null)
                {
                    boundary = true;
                }
                if (!continuitySet)
                {
                    singleContinuity = slot.ContinuityId;
                    continuitySet = true;
                }
                else if (!string.Equals(singleContinuity, slot.ContinuityId, StringComparison.Ordinal))
                {
                    boundary = true;
                }

                totalSamples += slot.SampleCount;
                if (slot.Cpu is { Count: > 0 } c) { cpuSum += c.Sum; cpuCnt += c.Count; }
                if (slot.Memory is { Count: > 0 } m) { memSum += m.Sum; memCnt += m.Count; }
                if (slot.DiskRead is { Count: > 0 } dr) { drSum += dr.Sum; drCnt += dr.Count; }
                if (slot.DiskWrite is { Count: > 0 } dw) { dwSum += dw.Sum; dwCnt += dw.Count; }
                if (slot.NetRecv is { Count: > 0 } nr) { nrSum += nr.Sum; nrCnt += nr.Count; }
                if (slot.NetSend is { Count: > 0 } ns) { nsSum += ns.Sum; nsCnt += ns.Count; }

                lastKnown = slot;
                prevInBucket = slot;
            }

            if (knownCount == 0 || lastKnown is null || firstKnown is null)
            {
                result.Add(new ResourceHistoryPoint(mid, null, SampleCount: 0, BreakBefore: true));
                previousKnown = null;
                previousEmittedAt = mid;
                continue;
            }

            // Check partial metric gaps across slots inside this bucket.
            if ((cpuCnt > 0 && cpuCnt < totalSamples)
                || (memCnt > 0 && memCnt < totalSamples)
                || (drCnt > 0 && drCnt < totalSamples)
                || (dwCnt > 0 && dwCnt < totalSamples)
                || (nrCnt > 0 && nrCnt < totalSamples)
                || (nsCnt > 0 && nsCnt < totalSamples))
            {
                boundary = true;
            }

            if (previousKnown is null && index > 0)
            {
                boundary = true;
            }
            else if (previousKnown is not null
                && (firstKnown.FirstAt - previousKnown.LastAt > MaximumContinuousGap
                    || previousKnown.ContinuityId is null
                    || !string.Equals(firstKnown.ContinuityId, previousKnown.ContinuityId, StringComparison.Ordinal)))
            {
                boundary = true;
            }

            var at = lastKnown.LastAt;
            if (at < bucketFrom) { at = bucketFrom; }
            if (at > bucketTo) { at = bucketTo; }
            if (previousEmittedAt is { } prevAt && at <= prevAt)
            {
                at = prevAt.AddTicks(1) <= bucketTo ? prevAt.AddTicks(1) : bucketTo;
            }

            var clampedSamples = Math.Min(totalSamples, MonitoringHistoryProjection.MaximumInputFrames);
            result.Add(new ResourceHistoryPoint(
                at,
                boundary ? null : singleContinuity,
                Mean(cpuSum, cpuCnt),
                Mean(memSum, memCnt),
                Mean(drSum, drCnt),
                Mean(dwSum, dwCnt),
                Mean(nrSum, nrCnt),
                Mean(nsSum, nsCnt),
                clampedSamples,
                boundary));

            previousKnown = hasAnyUnknown && list[^1].HasUnknownOnly ? null : lastKnown;
            previousEmittedAt = at;
        }

        var knownSlots = ordered.Where(slot => !slot.HasUnknownOnly && slot.SampleCount > 0).ToArray();
        var summarized = ordered.Any(slot => slot.FirstAt != slot.LastAt);
        var gaps = truncated || knownSlots.Length == 0 || ordered.Any(slot => slot.HasUnknownOnly || slot.Boundary)
            || knownSlots[0].FirstAt - query.From > MaximumContinuousGap
            || query.To - knownSlots[^1].LastAt > MaximumContinuousGap
            || knownSlots.Zip(knownSlots.Skip(1)).Any(pair => pair.Second.FirstAt - pair.First.LastAt > MaximumContinuousGap);
        return new ResourceHistoryResult(1, query.Source, query.TaskName, query.TaskIdentity, query.From, query.To,
            cadence, bucketSeconds, result, retainedFrom is { } firstAt ? Max(firstAt, query.From) : null,
            latestRecordAt is { } lastAt ? Min(lastAt, query.To) : null, truncated, warning, query.RemoteHostId,
            new HistoryCoverage(retainedFrom, latestRecordAt, gaps, false, summarized, summarized ? SlotMinutes * 60 : cadence,
                warning ?? (gaps ? "Requested window contains missing or unknown resource captures." : null),
                !(retainedFrom < query.From || latestRecordAt > query.To)));
    }

    // Allocate a summary proportionally across intersecting display buckets. The response
    // advertises its five-minute resolution; this never claims fine-grained metric changes.
    // Rounded cumulative counts conserve captures/weights instead of dropping narrow buckets.
    private static RollupResourceSlot? SliceResourceSlot(RollupResourceSlot slot, DateTimeOffset from, DateTimeOffset to, bool includeEnd)
    {
        // A slot with an internal gap/restart cannot be distributed over that gap.
        // Keep its aggregate at the last real capture and leave intervening buckets unknown.
        if (slot.Boundary || slot.HasUnknownOnly)
        {
            return slot.LastAt >= from && (slot.LastAt < to || includeEnd && slot.LastAt == to) ? slot : null;
        }
        if (slot.FirstAt == slot.LastAt)
        {
            return slot.LastAt >= from && (slot.LastAt < to || includeEnd && slot.LastAt == to) ? slot : null;
        }
        var span = (slot.LastAt - slot.FirstAt).Ticks;
        double Position(DateTimeOffset at) => Math.Clamp((at - slot.FirstAt).Ticks / (double)span, 0, 1);
        var low = Position(from); var high = Position(to);
        if (high <= low) { return null; }
        int Portion(int count) => (int)Math.Round(count * high) - (int)Math.Round(count * low);
        var samples = Portion(slot.SampleCount);
        if (!slot.HasUnknownOnly && samples <= 0) { return null; }
        RollupMetricAggregate? Slice(RollupMetricAggregate? metric) => metric is { Count: > 0 }
            ? new(metric.Sum * Portion(metric.Count) / metric.Count, Portion(metric.Count)) : null;
        return slot with
        {
            FirstAt = Max(from, slot.FirstAt), LastAt = Min(to.AddTicks(includeEnd ? 0 : -1), slot.LastAt),
            SampleCount = samples, Cpu = Slice(slot.Cpu), Memory = Slice(slot.Memory),
            DiskRead = Slice(slot.DiskRead), DiskWrite = Slice(slot.DiskWrite), NetRecv = Slice(slot.NetRecv), NetSend = Slice(slot.NetSend),
        };
    }

    private static RollupTask BuildTaskRollup(
        DateTimeOffset hourStart,
        string taskName,
        string taskIdentity,
        MonitoringHistoryFrame[] deduped)
    {
        var intervals = new List<HealthHistoryInterval>();
        var healthBuckets = new HealthSlotAccumulator[SlotsPerHour];
        var resourcePoints = new RawResourcePoint[deduped.Length];
        DateTimeOffset? firstObserved = null;
        DateTimeOffset? lastObserved = null;
        RollupTaskTail? tail = null;

        for (var i = 0; i < deduped.Length; i++)
        {
            var frame = deduped[i];
            var instanceKey = InstanceKey(frame);
            var sample = (frame.Tasks ?? []).LastOrDefault(task => task is not null
                && string.Equals(task.TaskName, taskName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(task.TaskIdentity, taskIdentity, StringComparison.Ordinal));

            if (sample is not null)
            {
                firstObserved ??= frame.ObservedAt;
                lastObserved = frame.ObservedAt;
            }

            var effective = sample ?? new TaskHistorySample(taskName, taskIdentity, ObservationHealth.Unknown);

            resourcePoints[i] = sample is null
                ? RawResourcePoint.Unknown(frame.ObservedAt)
                : new RawResourcePoint(
                    frame.ObservedAt,
                    sample.ResourceIdentity is { } rid ? $"{instanceKey}:{rid}" : null,
                    Cpu(sample.CpuPercent),
                    Nonnegative(sample.WorkingSetBytes),
                    Nonnegative(sample.DiskReadBytesPerSecond),
                    Nonnegative(sample.DiskWriteBytesPerSecond),
                    Nonnegative(sample.NetworkReceiveBytesPerSecond),
                    Nonnegative(sample.NetworkSendBytesPerSecond));

            if (i == deduped.Length - 1)
            {
                tail = new RollupTaskTail(
                    frame.ObservedAt,
                    instanceKey,
                    effective.Health,
                    effective.ValidUntil,
                    effective.CpuPercent,
                    effective.WorkingSetBytes,
                    effective.PhysicalMemoryBytes);
                continue;
            }

            var next = deduped[i + 1];
            var end = frame.ObservedAt;
            if (string.Equals(InstanceKey(next), instanceKey, StringComparison.Ordinal))
            {
                end = Min(next.ObservedAt, frame.ObservedAt + MonitoringHistoryProjection.SamplingInterval);
            }
            if (effective.ValidUntil is { } validUntil) { end = Min(end, validUntil); }
            var start = frame.ObservedAt;
            if (end <= start) { continue; }

            if (effective.Health is ObservationHealth.Healthy or ObservationHealth.Fault)
            {
                AddMergedInterval(intervals, start, end, effective.Health);
            }

            // Distribute span across intersecting 5-minute health slots within this hour.
            var firstSlot = Math.Clamp((int)((start - hourStart).Ticks / SlotDuration.Ticks), 0, SlotsPerHour - 1);
            var lastSlot = Math.Clamp((int)((end.AddTicks(-1) - hourStart).Ticks / SlotDuration.Ticks), 0, SlotsPerHour - 1);
            for (var s = firstSlot; s <= lastSlot; s++)
            {
                var slotStart = hourStart.AddMinutes(s * SlotMinutes);
                var slotEnd = slotStart + SlotDuration;
                var segStart = Max(start, slotStart);
                var segEnd = Min(end, slotEnd);
                var seconds = (segEnd - segStart).TotalSeconds;
                if (seconds <= 0) { continue; }
                ref var acc = ref healthBuckets[s];
                acc.HasData = true;
                if (effective.Health == ObservationHealth.Healthy) { acc.HealthySeconds += seconds; }
                else if (effective.Health == ObservationHealth.Fault) { acc.FaultSeconds += seconds; }
                if (effective.CpuPercent is { } cpu && double.IsFinite(cpu) && cpu is >= 0 and <= 100)
                {
                    acc.CpuWeighted += cpu * seconds; acc.CpuSeconds += seconds;
                }
                if (effective.WorkingSetBytes is { } working && working >= 0)
                {
                    acc.WorkingSetWeighted += working * seconds; acc.WorkingSetSeconds += seconds;
                    if (effective.PhysicalMemoryBytes is { } physical && physical > 0)
                    {
                        acc.MemoryPctWeighted += working * 100d / physical * seconds; acc.MemoryPctSeconds += seconds;
                    }
                }
            }
        }

        var healthSlots = new List<RollupTaskHealthSlot>(SlotsPerHour);
        for (var s = 0; s < SlotsPerHour; s++)
        {
            if (!healthBuckets[s].HasData) { continue; }
            var acc = healthBuckets[s];
            healthSlots.Add(new RollupTaskHealthSlot(s, acc.HealthySeconds, acc.FaultSeconds,
                acc.CpuWeighted, acc.CpuSeconds, acc.MemoryPctWeighted, acc.MemoryPctSeconds,
                acc.WorkingSetWeighted, acc.WorkingSetSeconds));
        }

        var resourceSlots = BuildResourceSlots(hourStart, resourcePoints);
        return new RollupTask(taskName, taskIdentity, firstObserved, lastObserved, intervals, healthSlots, tail, resourceSlots);
    }

    private static List<RollupResourceSlot> BuildResourceSlots(DateTimeOffset hourStart, RawResourcePoint[] points)
    {
        if (points.Length == 0) { return []; }
        var buckets = new List<RawResourcePoint>?[SlotsPerHour];
        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];
            var idx = Math.Clamp((int)((point.At - hourStart).Ticks / SlotDuration.Ticks), 0, SlotsPerHour - 1);
            (buckets[idx] ??= []).Add(point);
        }

        var slots = new List<RollupResourceSlot>(SlotsPerHour);
        for (var idx = 0; idx < SlotsPerHour; idx++)
        {
            var list = buckets[idx];
            if (list is null || list.Count == 0) { continue; }

            var knownCount = 0;
            var hasUnknown = false;
            var boundary = false;
            string? singleContinuity = null;
            var continuitySet = false;
            double cpuSum = 0, memSum = 0, drSum = 0, dwSum = 0, nrSum = 0, nsSum = 0;
            int cpuCnt = 0, memCnt = 0, drCnt = 0, dwCnt = 0, nrCnt = 0, nsCnt = 0;
            DateTimeOffset? firstKnownAt = null;
            DateTimeOffset? lastKnownAt = null;
            RawResourcePoint? prev = null;

            foreach (var p in list)
            {
                if (!p.IsKnown)
                {
                    hasUnknown = true;
                    boundary = true;
                    prev = null;
                    continue;
                }

                knownCount++;
                firstKnownAt ??= p.At;
                lastKnownAt = p.At;
                if (prev is { } previousPoint && p.At - previousPoint.At > MaximumContinuousGap) { boundary = true; }
                if (p.ContinuityId is null) { boundary = true; }
                if (!continuitySet)
                {
                    singleContinuity = p.ContinuityId;
                    continuitySet = true;
                }
                else if (!string.Equals(singleContinuity, p.ContinuityId, StringComparison.Ordinal))
                {
                    boundary = true;
                }

                if (p.Cpu is { } c) { cpuSum += c; cpuCnt++; }
                if (p.Memory is { } m) { memSum += m; memCnt++; }
                if (p.DiskRead is { } dr) { drSum += dr; drCnt++; }
                if (p.DiskWrite is { } dw) { dwSum += dw; dwCnt++; }
                if (p.NetRecv is { } nr) { nrSum += nr; nrCnt++; }
                if (p.NetSend is { } ns) { nsSum += ns; nsCnt++; }
                prev = p;
            }

            if (knownCount == 0)
            {
                if (hasUnknown)
                {
                    slots.Add(new RollupResourceSlot(idx, list[0].At, list[^1].At, null, true, 0, HasUnknownOnly: true));
                }
                continue;
            }

            if ((cpuCnt > 0 && cpuCnt < knownCount)
                || (memCnt > 0 && memCnt < knownCount)
                || (drCnt > 0 && drCnt < knownCount)
                || (dwCnt > 0 && dwCnt < knownCount)
                || (nrCnt > 0 && nrCnt < knownCount)
                || (nsCnt > 0 && nsCnt < knownCount))
            {
                boundary = true;
            }

            slots.Add(new RollupResourceSlot(
                idx,
                firstKnownAt!.Value,
                lastKnownAt!.Value,
                boundary ? null : singleContinuity,
                boundary,
                knownCount,
                HasUnknownOnly: false,
                cpuCnt > 0 ? new(cpuSum, cpuCnt) : null,
                memCnt > 0 ? new(memSum, memCnt) : null,
                drCnt > 0 ? new(drSum, drCnt) : null,
                dwCnt > 0 ? new(dwSum, dwCnt) : null,
                nrCnt > 0 ? new(nrSum, nrCnt) : null,
                nsCnt > 0 ? new(nsSum, nsCnt) : null));
        }
        return slots;
    }

    private static MonitoringHistoryBucket AggregateSlices(
        IReadOnlyList<HealthTimeSlice> slices,
        int first,
        int endExclusive,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyList<HealthHistoryInterval> intervals)
    {
        double healthy = 0, fault = 0, cpuWeighted = 0, cpuSeconds = 0, memoryWeighted = 0, memorySeconds = 0;
        double workingWeighted = 0, workingSeconds = 0;

        for (var i = first; i < endExclusive; i++)
        {
            var slice = slices[i];
            var sliceDuration = (slice.To - slice.From).TotalSeconds;
            if (sliceDuration <= 0) { continue; }
            var overlap = (Min(to, slice.To) - Max(from, slice.From)).TotalSeconds;
            if (overlap <= 0) { continue; }
            var ratio = overlap >= sliceDuration ? 1d : overlap / sliceDuration;
            healthy += slice.HealthySeconds * ratio;
            fault += slice.FaultSeconds * ratio;
            cpuWeighted += slice.CpuWeighted * ratio;
            cpuSeconds += slice.CpuSeconds * ratio;
            memoryWeighted += slice.MemoryPctWeighted * ratio;
            memorySeconds += slice.MemoryPctSeconds * ratio;
            workingWeighted += slice.WorkingSetWeighted * ratio;
            workingSeconds += slice.WorkingSetSeconds * ratio;
        }

        healthy = 0; fault = 0;
        foreach (var interval in intervals)
        {
            var seconds = (Min(to, interval.To) - Max(from, interval.From)).TotalSeconds;
            if (seconds <= 0) { continue; }
            if (interval.Health == ObservationHealth.Healthy) { healthy += seconds; }
            else if (interval.Health == ObservationHealth.Fault) { fault += seconds; }
        }
        var duration = (to - from).TotalSeconds;
        var known = Math.Min(duration, healthy + fault);
        return new MonitoringHistoryBucket(
            from,
            to,
            healthy,
            fault,
            Math.Max(0, duration - known),
            known > 0 ? Math.Clamp(healthy * 100d / (healthy + fault), 0, 100) : null,
            Math.Clamp(known * 100d / duration, 0, 100),
            cpuSeconds > 0 ? cpuWeighted / cpuSeconds : null,
            memorySeconds > 0 ? memoryWeighted / memorySeconds : null,
            workingSeconds > 0 ? workingWeighted / workingSeconds : null);
    }

    private static void AddMergedInterval(List<HealthHistoryInterval> intervals, DateTimeOffset start, DateTimeOffset end, ObservationHealth health)
    {
        if (intervals.Count > 0 && intervals[^1] is { } last && last.To == start && last.Health == health)
        {
            intervals[^1] = last with { To = end };
        }
        else
        {
            intervals.Add(new HealthHistoryInterval(start, end, health));
        }
    }

    private static RawResourcePoint ToDurableRawPoint(MonitoringHistoryFrame frame, ResourceHistoryQuery query, string? remoteHostIdentity)
    {
        if (query.RemoteHostId is not null)
        {
            var remote = frame.RemoteHosts?.FirstOrDefault(item =>
                string.Equals(item.HostId, query.RemoteHostId, StringComparison.OrdinalIgnoreCase)
                && (remoteHostIdentity is null || string.Equals(item.HostIdentity, remoteHostIdentity, StringComparison.Ordinal)));
            return remote?.Host is null
                ? RawResourcePoint.Unknown(frame.ObservedAt)
                : ToHostPoint(frame.ObservedAt, $"{frame.AgentInstanceId}:{remote.HostIdentity}:{remote.SessionEpoch}", remote.Host);
        }
        if (query.TaskName is null)
        {
            return ToHostPoint(frame.ObservedAt, frame.AgentInstanceId, frame.Host);
        }
        var task = frame.Tasks.FirstOrDefault(row =>
            string.Equals(row.TaskIdentity, query.TaskIdentity, StringComparison.Ordinal)
            && string.Equals(row.TaskName, query.TaskName, StringComparison.OrdinalIgnoreCase));
        return task is null
            ? RawResourcePoint.Unknown(frame.ObservedAt)
            : new RawResourcePoint(
                frame.ObservedAt,
                task.ResourceIdentity is { } rid ? $"{frame.AgentInstanceId}:{rid}" : null,
                Cpu(task.CpuPercent),
                Nonnegative(task.WorkingSetBytes),
                Nonnegative(task.DiskReadBytesPerSecond),
                Nonnegative(task.DiskWriteBytesPerSecond),
                Nonnegative(task.NetworkReceiveBytesPerSecond),
                Nonnegative(task.NetworkSendBytesPerSecond));
    }

    private static RawResourcePoint ToHostPoint(DateTimeOffset at, string continuityId, HostHistorySample? host) =>
        host is null
            ? RawResourcePoint.Unknown(at)
            : new RawResourcePoint(at, continuityId, Cpu(host.CpuPercent), Nonnegative(host.MemoryUsedBytes),
                Nonnegative(host.DiskReadBytesPerSecond), Nonnegative(host.DiskWriteBytesPerSecond),
                Nonnegative(host.NetworkReceiveBytesPerSecond), Nonnegative(host.NetworkSendBytesPerSecond));

    private static string InstanceKey(MonitoringHistoryFrame frame) => $"{frame.AgentInstanceId}:{frame.EpochSequence}";
    private static double? Nonnegative(double? value) => value is { } number && double.IsFinite(number) && number >= 0 ? number : null;
    private static double? Cpu(double? value) => value is >= 0 and <= 100 ? value : null;
    private static double? Mean(double sum, int count) => count > 0 && double.IsFinite(sum / count) ? sum / count : null;
    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    internal sealed record HealthTimeSlice(
        DateTimeOffset From,
        DateTimeOffset To,
        double HealthySeconds,
        double FaultSeconds,
        double CpuWeighted,
        double CpuSeconds,
        double MemoryPctWeighted,
        double MemoryPctSeconds,
        double WorkingSetWeighted,
        double WorkingSetSeconds);

    internal sealed record HourHealthContribution(
        DateTimeOffset HourUtc,
        DateTimeOffset? FirstFrameAt,
        string? FirstFrameInstanceId,
        DateTimeOffset? FirstObservedAt,
        DateTimeOffset? LastObservedAt,
        IReadOnlyList<HealthHistoryInterval> Intervals,
        IReadOnlyList<HealthTimeSlice> Slices,
        RollupTaskTail? Tail,
        bool IsSummarized = false);

    private struct HealthSlotAccumulator
    {
        public bool HasData;
        public double HealthySeconds, FaultSeconds;
        public double CpuWeighted, CpuSeconds;
        public double MemoryPctWeighted, MemoryPctSeconds;
        public double WorkingSetWeighted, WorkingSetSeconds;
    }

    private readonly record struct RawResourcePoint(
        DateTimeOffset At,
        string? ContinuityId,
        double? Cpu,
        double? Memory,
        double? DiskRead,
        double? DiskWrite,
        double? NetRecv,
        double? NetSend)
    {
        public bool IsKnown => Cpu is not null || Memory is not null || DiskRead is not null
            || DiskWrite is not null || NetRecv is not null || NetSend is not null;

        public static RawResourcePoint Unknown(DateTimeOffset at) => new(at, null, null, null, null, null, null, null);
    }

    private sealed class TaskKeyComparer : IEqualityComparer<(string TaskName, string TaskIdentity)>
    {
        public static readonly TaskKeyComparer Instance = new();
        public bool Equals((string TaskName, string TaskIdentity) x, (string TaskName, string TaskIdentity) y) =>
            string.Equals(x.TaskName, y.TaskName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.TaskIdentity, y.TaskIdentity, StringComparison.Ordinal);
        public int GetHashCode((string TaskName, string TaskIdentity) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TaskName), StringComparer.Ordinal.GetHashCode(obj.TaskIdentity));
    }

    private sealed class RemoteKeyComparer : IEqualityComparer<(string HostId, string HostIdentity)>
    {
        public static readonly RemoteKeyComparer Instance = new();
        public bool Equals((string HostId, string HostIdentity) x, (string HostId, string HostIdentity) y) =>
            string.Equals(x.HostId, y.HostId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.HostIdentity, y.HostIdentity, StringComparison.Ordinal);
        public int GetHashCode((string HostId, string HostIdentity) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.HostId), StringComparer.Ordinal.GetHashCode(obj.HostIdentity));
    }
}
