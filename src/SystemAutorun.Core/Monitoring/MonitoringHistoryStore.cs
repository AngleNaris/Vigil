using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SystemAutorun.Core.Infrastructure;
using SystemAutorun.Core.Ipc;
using SystemAutorun.Core.Models;

namespace SystemAutorun.Core.Monitoring;

public sealed record MonitoringHistoryLimits(
    long MaximumBytes = 256L * 1024 * 1024,
    int SegmentBytes = 4 * 1024 * 1024,
    int RecordBytes = 256 * 1024,
    int MaximumFiles = 2048);

// Agent-only single writer; frontends query through IPC, never open this as another writer.
public sealed class MonitoringHistoryStore : IDisposable
{
    private static readonly Regex FilePattern = new("^history-v1-([0-9]{10})-([0-9a-f]{32})\\.jsonl(\\.gz)?$", RegexOptions.CultureInvariant);
    private static readonly Regex RollupPattern = new("^rollup-v1-([0-9]{10})\\.json\\.gz$", RegexOptions.CultureInvariant);
    private static readonly Regex TempPattern = new("^(?:history-v1-[0-9]{10}-[0-9a-f]{32}\\.jsonl(?:\\.gz)?|rollup-v1-[0-9]{10}\\.json\\.gz|pruned-v1)\\.[0-9a-f]{32}\\.tmp$", RegexOptions.CultureInvariant);
    internal const int CompressionThresholdBytes = 64 * 1024;
    private const int MaximumRollupDecompressedBytes = 8 * 1024 * 1024;
    private const int MaximumMaintenanceSegmentsPerAppend = 2;
    private const int MaximumMaintenanceRollupsPerAppend = 2;

    private readonly string _root;
    private readonly string _rootId;
    private readonly string _userKey;
    private readonly string _directory;
    private readonly MonitoringHistoryLimits _limits;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, CachedSegment> _segmentCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _segmentLru = new();
    private readonly Dictionary<string, CachedRollup> _rollupCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _rollupLru = new();
    private readonly Dictionary<string, string> _internPool = new(StringComparer.Ordinal);
    private long _cachedSegmentBytes;
    private const int MaximumCachedSegments = 1024;
    private const int MinimumRetainedSegments = 32;
    private const long MaximumCachedSegmentBytes = 96L * 1024 * 1024;
    private const int MaximumCachedRollups = 1024;
    private const int MaximumInternPoolEntries = 4096;
    private int _pendingWriters;
    private bool _hasPendingArchiveMaintenance = true;
    private readonly FileStream _writerLease;
    private string? _currentFile;
    private string? _currentHour;
    private DateTimeOffset? _prunedThrough;
    private DateTimeOffset? _rawPrunedThrough;
    private DateTimeOffset? _highWaterAt;
    private DateTimeOffset? _ambiguousFrom;
    private DateTimeOffset? _ambiguousThrough;
    private long _epochSequence = 1;
    private long _invalidBeforeEpoch;
    private bool _disposed;

    public MonitoringHistoryStore(ProjectPaths paths, MonitoringHistoryLimits? limits = null, TimeProvider? clock = null)
    {
        var endpoint = AgentProtocol.ForRoot(paths.RootDirectory);
        _root = endpoint.RootDirectory;
        _rootId = endpoint.RootId;
        _limits = limits ?? new MonitoringHistoryLimits();
        if (_limits.RecordBytes is < 1024 or > 256 * 1024 || _limits.SegmentBytes < _limits.RecordBytes
            || _limits.SegmentBytes > 4 * 1024 * 1024 || _limits.MaximumBytes < 2L * _limits.SegmentBytes
            || _limits.MaximumBytes > 512L * 1024 * 1024 || _limits.MaximumFiles is < 2 or > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(limits));
        }
        _clock = clock ?? TimeProvider.System;
        _userKey = CurrentUserIdentity.Key;
        // A moved/copied root gets a fresh namespace without deleting the old root's archive.
        _directory = Path.Combine(_root, ".autorun-state", _userKey, "monitoring", _rootId);
        EnsureDirectory();
        var leasePath = Path.Combine(_directory, "writer.lock");
        VerifyFile(leasePath);
        _writerLease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        try
        {
            var markerPath = Path.Combine(_directory, "pruned-v1.json");
            VerifyFile(markerPath);
            if (File.Exists(markerPath))
            {
                if (new FileInfo(markerPath).Length > 4096) { throw new IOException("History retention marker is oversized."); }
                var marker = JsonSerializer.Deserialize<PrunedMarker>(File.ReadAllBytes(markerPath), AgentProtocol.JsonOptions);
                if (marker is not { SchemaVersion: 1 } || marker.RootId != _rootId)
                {
                    throw new IOException("History retention marker is invalid.");
                }
                if ((marker.AmbiguousFrom is null) != (marker.AmbiguousThrough is null)
                    || marker.AmbiguousFrom > marker.AmbiguousThrough)
                {
                    throw new IOException("History clock marker is invalid.");
                }
                if (marker.EpochSequence < 0 || marker.InvalidBeforeEpoch < 0
                    || marker.InvalidBeforeEpoch > marker.EpochSequence)
                {
                    throw new IOException("History epoch marker is invalid.");
                }
                var now = _clock.GetUtcNow();
                _prunedThrough = marker.Through is { } through && through > now ? now : marker.Through;
                _rawPrunedThrough = marker.RawThrough is { } rawThrough && rawThrough > now ? now : marker.RawThrough;
                _highWaterAt = marker.HighWaterAt;
                _ambiguousFrom = marker.AmbiguousFrom;
                _ambiguousThrough = marker.AmbiguousThrough;
                _epochSequence = checked(marker.EpochSequence + 1);
                _invalidBeforeEpoch = marker.InvalidBeforeEpoch;
            }
            foreach (var path in EnumerateFiles().Where(path => TempPattern.IsMatch(Path.GetFileName(path))))
            {
                VerifyFile(path);
                File.Delete(path);
            }
        }
        catch { _writerLease.Dispose(); throw; }
    }

    public string DirectoryPath => _directory;
    public long MaximumBytes => _limits.MaximumBytes;
    private bool ArchivingEnabled => _limits.SegmentBytes >= CompressionThresholdBytes;

    public async Task AppendAsync(MonitoringHistoryFrame frame, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFrame(frame);
        Interlocked.Increment(ref _pendingWriters);
        try
        {
            if (!await _gate.WaitAsync(TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false)
                && !await _gate.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false))
            {
                throw new TimeoutException("History writer remained busy after one bounded contention retry; this observation was not persisted.");
            }
        }
        finally { Interlocked.Decrement(ref _pendingWriters); }
        try
        {
            EnsureDirectory();
            if (frame.ObservedAt > _clock.GetUtcNow() + TimeSpan.FromSeconds(5))
            {
                throw new ArgumentException("Cannot append a future observation.");
            }
            var ambiguousFrom = _ambiguousFrom;
            var ambiguousThrough = _ambiguousThrough;
            var epoch = _epochSequence;
            var invalidBeforeEpoch = _invalidBeforeEpoch;
            var clockRolledBack = false;
            if (_highWaterAt is { } previous && frame.ObservedAt <= previous)
            {
                var from = frame.ObservedAt - MonitoringHistoryProjection.SamplingInterval;
                ambiguousFrom = ambiguousFrom is { } priorFrom && priorFrom < from ? priorFrom : from;
                ambiguousThrough = ambiguousThrough is { } priorThrough && priorThrough > previous ? priorThrough : previous;
                epoch = checked(_epochSequence + 1);
                invalidBeforeEpoch = epoch;
                _currentFile = null;
                _currentHour = null;
                clockRolledBack = true;
            }
            frame = frame with { EpochSequence = epoch };
            var encoded = JsonSerializer.SerializeToUtf8Bytes(frame, AgentProtocol.JsonOptions);
            if (encoded.Length + 1 > _limits.RecordBytes) { throw new IOException("History sample exceeds the record byte limit."); }
            var line = new byte[encoded.Length + 1];
            encoded.CopyTo(line, 0);
            line[^1] = (byte)'\n';
            // Persist timestamp/epoch before the line. A corrected clock starts a new epoch;
            // old overlapping data is unknown without suppressing fresh post-correction samples.
            await SaveMarkerAsync(new PrunedMarker(1, _rootId, _prunedThrough, frame.ObservedAt,
                ambiguousFrom, ambiguousThrough, epoch, invalidBeforeEpoch, _rawPrunedThrough), cancellationToken).ConfigureAwait(false);
            if (clockRolledBack && ambiguousFrom is { } rFrom && ambiguousThrough is { } rTo)
            {
                DeleteOverlappingRollups(rFrom, rTo);
            }
            var hour = frame.ObservedAt.UtcDateTime.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);
            var rolledOver = false;
            if (_currentHour != hour || _currentFile is null
                || new FileInfo(_currentFile).Length + line.Length > _limits.SegmentBytes)
            {
                rolledOver = _currentFile is not null;
                _currentFile = null;
                _currentHour = null;
            }
            if (ArchivingEnabled && (rolledOver || _hasPendingArchiveMaintenance))
            {
                _hasPendingArchiveMaintenance = await MaintainSealedArchivesAsync(hour, cancellationToken).ConfigureAwait(false);
            }
            await PruneAsync(line.Length, _currentFile is null ? 1 : 0, cancellationToken).ConfigureAwait(false);
            if (_currentFile is null)
            {
                var target = Path.Combine(_directory, $"history-v1-{hour}-{Guid.CreateVersion7():N}.jsonl");
                var temporary = target + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    VerifyFile(temporary);
                    await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 8192, FileOptions.Asynchronous | FileOptions.WriteThrough))
                    {
                        await output.WriteAsync(line, cancellationToken).ConfigureAwait(false);
                        output.Flush(flushToDisk: true);
                    }
                    VerifyFile(target);
                    File.Move(temporary, target);
                    _currentFile = target;
                    _currentHour = hour;
                }
                finally
                {
                    VerifyFile(temporary);
                    if (File.Exists(temporary)) { File.Delete(temporary); }
                }
            }
            else
            {
                VerifyFile(_currentFile);
                await using var output = new FileStream(_currentFile, FileMode.Append, FileAccess.Write,
                    FileShare.Read, 8192, FileOptions.Asynchronous | FileOptions.WriteThrough);
                await output.WriteAsync(line, cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
        }
        catch
        {
            // Never append another JSON line onto a possibly torn previous line.
            _currentFile = null;
            _currentHour = null;
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task<MonitoringHistoryResult> QueryAsync(MonitoringHistoryQuery query, string activeInstanceId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var now = _clock.GetUtcNow();
        MonitoringHistoryProjection.ValidateQuery(query, now);
        // A retained summary is useful even when the requested buckets are finer than its
        // resolution. Never bypass the only surviving copy of a cold hour.
        {
            var rollupPlan = await ReadRollupHealthPlanAsync(query, now, activeInstanceId, cancellationToken).ConfigureAwait(false);
            if (rollupPlan is not null)
            {
                var result = MonitoringHistoryRollup.ProjectHealth(rollupPlan.Hours, query, rollupPlan.AsOf,
                    rollupPlan.ActiveInstanceId, rollupPlan.Truncated, rollupPlan.Warning);
                return result with { Coverage = result.Coverage! with { RetentionTruncated = rollupPlan.RetentionTruncated } };
            }
        }
        var page = await ReadPageAsync(query.From, query.To, now, activeInstanceId, cancellationToken).ConfigureAwait(false);
        var raw = MonitoringHistoryProjection.Project(page.Frames, query, page.AsOf, page.ActiveInstanceId, page.Truncated, page.Warning);
        return raw with { Coverage = raw.Coverage! with { RetentionTruncated = page.RetentionTruncated } };
    }

    public async Task<ResourceHistoryResult> QueryResourcesAsync(ResourceHistoryQuery query, string activeInstanceId,
        CancellationToken cancellationToken = default, string? remoteHostIdentity = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var now = _clock.GetUtcNow(); ResourceHistoryProjection.ValidateQuery(query, now);
        if (query.Source != ResourceHistorySource.Durable) { throw new ArgumentException("Recent resource history is memory-only."); }
        {
            var rollupPlan = await ReadRollupResourcePlanAsync(query, now, activeInstanceId, remoteHostIdentity, cancellationToken).ConfigureAwait(false);
            if (rollupPlan is not null)
            {
                var result = MonitoringHistoryRollup.ProjectResources(rollupPlan.Slots, query, rollupPlan.AsOf,
                    rollupPlan.Truncated, rollupPlan.Warning);
                return result with { Coverage = result.Coverage! with { RetentionTruncated = rollupPlan.RetentionTruncated } };
            }
        }
        var page = await ReadPageAsync(query.From, query.To, now, activeInstanceId, cancellationToken).ConfigureAwait(false);
        var raw = ResourceHistoryProjection.ProjectDurable(page.Frames, query, page.AsOf, page.Truncated, page.Warning, remoteHostIdentity);
        return raw with { Coverage = raw.Coverage! with { RetentionTruncated = page.RetentionTruncated } };
    }

    private async Task<RollupHealthReadPlan?> ReadRollupHealthPlanAsync(
        MonitoringHistoryQuery query,
        DateTimeOffset asOf,
        string activeInstanceId,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Volatile.Read(ref _pendingWriters) > 0) { throw new TimeoutException("History writer has priority over new reads."); }
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(3.5), cancellationToken).ConfigureAwait(false))
        {
            throw new TimeoutException("History reader is busy.");
        }
        try
        {
            if (Volatile.Read(ref _pendingWriters) > 0) { throw new TimeoutException("History writer has priority over queued reads."); }
            EnsureDirectory();
            var rollups = OwnedRollups();
            if (rollups.Count == 0) { return null; }

            var rawFiles = OwnedFiles();
            var rawByHour = rawFiles.GroupBy(file => file.Hour).ToDictionary(g => g.Key, g => g.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray());
            var rollupByHour = rollups.ToDictionary(r => r.Hour, r => r);

            var allHours = rawByHour.Keys.Union(rollupByHour.Keys)
                .Where(hour => hour <= query.To && hour.AddHours(1) > query.From - MonitoringHistoryProjection.SamplingInterval)
                .OrderBy(hour => hour)
                .ToArray();

            var truncated = _prunedThrough is { } through && query.From < through;
            var retentionTruncated = truncated;
            var warning = truncated ? "Older history was removed by retention/capacity; missing time is unknown." : null;
            using var readBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readBudget.CancelAfter(TimeSpan.FromSeconds(5));

            var (ambiguousFrom, ambiguousThrough, invalidBeforeEpoch, clockIsBehind) = ResolveClockAmbiguity();
            var fromHour = TruncateToHour(query.From);
            var toHour = TruncateToHour(query.To);
            var currentHour = _currentHour is not null && DateTimeOffset.TryParseExact(_currentHour, "yyyyMMddHH",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedCur)
                ? parsedCur : (DateTimeOffset?)null;

            var contributions = new List<MonitoringHistoryRollup.HourHealthContribution>(allHours.Length);
            var totalRawFramesRead = 0;
            long bytesRead = 0;
            var activeEpoch = _epochSequence;
            var activeKey = $"{activeInstanceId}:{activeEpoch}";

            try
            {
                foreach (var hour in allHours)
                {
                    var isBoundaryHour = hour <= fromHour || hour >= toHour || (currentHour is { } cur && hour == cur);
                    var touchesAmbiguous = ambiguousFrom is { } af && ambiguousThrough is { } at
                        && hour.AddHours(1) >= af && hour <= at;

                    if (!touchesAmbiguous && rollupByHour.TryGetValue(hour, out var rollupFile))
                    {
                        rawByHour.TryGetValue(hour, out var matchingRaw);
                        var loaded = await TryReadValidRollupAsync(rollupFile, matchingRaw, invalidBeforeEpoch, readBudget.Token).ConfigureAwait(false);
                        if (loaded is not null && (!isBoundaryHour || matchingRaw is null || loaded.SourceFiles.Count != matchingRaw.Length))
                        {
                            if (!loaded.Valid) { truncated = true; warning ??= "Incomplete, oversized, or invalid history records were ignored."; }
                            contributions.Add(MonitoringHistoryRollup.FromRollupForHealth(loaded, query));
                            continue;
                        }
                    }

                    if (!rawByHour.TryGetValue(hour, out var hourFiles))
                    {
                        truncated = true;
                        warning ??= "Retained hourly summary is invalid or unavailable; missing time is unknown.";
                        continue;
                    }

                    var hourFrames = new List<MonitoringHistoryFrame>();
                    foreach (var file in hourFiles)
                    {
                        VerifyFile(file.Path);
                        if (file.Length > _limits.SegmentBytes || bytesRead + file.Length > _limits.MaximumBytes)
                        {
                            truncated = true;
                            warning = "History read byte limit reached; omitted records are unknown.";
                            continue;
                        }
                        var parsed = await ReadFramesAsync(file, hourFrames, readBudget.Token).ConfigureAwait(false);
                        bytesRead += file.Length;
                        if (!parsed) { truncated = true; warning = "Incomplete, oversized, or invalid history records were ignored."; }
                    }
                    totalRawFramesRead += hourFrames.Count;
                    if (totalRawFramesRead >= MonitoringHistoryProjection.MaximumInputFrames)
                    {
                        truncated = true;
                        warning = "History record limit reached; omitted records are unknown.";
                    }

                    var filtered = ApplyClockAmbiguityToFrames(hourFrames, query.From, query.To, activeInstanceId,
                        ambiguousFrom, ambiguousThrough, invalidBeforeEpoch, clockIsBehind, ref truncated, ref warning);
                    var normalized = filtered.OrderBy(f => f.EpochSequence)
                        .Select(f => f with { AgentInstanceId = $"{f.AgentInstanceId}:{f.EpochSequence}" })
                        .ToArray();
                    contributions.Add(MonitoringHistoryRollup.FromRawFramesForHealth(hour, normalized, query));
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                truncated = true;
                warning = "History read time limit reached; unreturned records are unknown.";
            }

            if (clockIsBehind && ambiguousFrom is { } cf && ambiguousThrough is { } ct && query.To >= cf && query.From <= ct)
            {
                truncated = true;
                warning = "Clock changed; overlapping old-epoch observations are conservatively unknown.";
            }

            return new RollupHealthReadPlan(contributions, asOf, activeKey, truncated, warning, retentionTruncated);
        }
        finally { _gate.Release(); }
    }

    private async Task<RollupResourceReadPlan?> ReadRollupResourcePlanAsync(
        ResourceHistoryQuery query,
        DateTimeOffset asOf,
        string activeInstanceId,
        string? remoteHostIdentity,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Volatile.Read(ref _pendingWriters) > 0) { throw new TimeoutException("History writer has priority over new reads."); }
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(3.5), cancellationToken).ConfigureAwait(false))
        {
            throw new TimeoutException("History reader is busy.");
        }
        try
        {
            if (Volatile.Read(ref _pendingWriters) > 0) { throw new TimeoutException("History writer has priority over queued reads."); }
            EnsureDirectory();
            var rollups = OwnedRollups();
            if (rollups.Count == 0) { return null; }

            var rawFiles = OwnedFiles();
            var rawByHour = rawFiles.GroupBy(file => file.Hour).ToDictionary(g => g.Key, g => g.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray());
            var rollupByHour = rollups.ToDictionary(r => r.Hour, r => r);

            var allHours = rawByHour.Keys.Union(rollupByHour.Keys)
                .Where(hour => hour <= query.To && hour.AddHours(1) > query.From - MonitoringHistoryProjection.SamplingInterval)
                .OrderBy(hour => hour)
                .ToArray();

            var truncated = _prunedThrough is { } through && query.From < through;
            var retentionTruncated = truncated;
            var warning = truncated ? "Older history was removed by retention/capacity; missing time is unknown." : null;
            using var readBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readBudget.CancelAfter(TimeSpan.FromSeconds(5));

            var (ambiguousFrom, ambiguousThrough, invalidBeforeEpoch, clockIsBehind) = ResolveClockAmbiguity();
            var fromHour = TruncateToHour(query.From);
            var toHour = TruncateToHour(query.To);
            var currentHour = _currentHour is not null && DateTimeOffset.TryParseExact(_currentHour, "yyyyMMddHH",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedCur)
                ? parsedCur : (DateTimeOffset?)null;

            var slots = new List<RollupResourceSlot>(allHours.Length * MonitoringHistoryRollup.SlotsPerHour);
            var totalRawFramesRead = 0;
            long bytesRead = 0;

            try
            {
                foreach (var hour in allHours)
                {
                    var isBoundaryHour = hour <= fromHour || hour >= toHour || (currentHour is { } cur && hour == cur);
                    var touchesAmbiguous = ambiguousFrom is { } af && ambiguousThrough is { } at
                        && hour.AddHours(1) >= af && hour <= at;

                    if (!touchesAmbiguous && rollupByHour.TryGetValue(hour, out var rollupFile))
                    {
                        rawByHour.TryGetValue(hour, out var matchingRaw);
                        var loaded = await TryReadValidRollupAsync(rollupFile, matchingRaw, invalidBeforeEpoch, readBudget.Token).ConfigureAwait(false);
                        if (loaded is not null && (!isBoundaryHour || matchingRaw is null || loaded.SourceFiles.Count != matchingRaw.Length))
                        {
                            if (!loaded.Valid) { truncated = true; warning ??= "Incomplete, oversized, or invalid history records were ignored."; }
                            slots.AddRange(MonitoringHistoryRollup.FromRollupForResources(loaded, query, remoteHostIdentity));
                            continue;
                        }
                    }

                    if (!rawByHour.TryGetValue(hour, out var hourFiles))
                    {
                        truncated = true;
                        warning ??= "Retained hourly summary is invalid or unavailable; missing time is unknown.";
                        continue;
                    }

                    var hourFrames = new List<MonitoringHistoryFrame>();
                    foreach (var file in hourFiles)
                    {
                        VerifyFile(file.Path);
                        if (file.Length > _limits.SegmentBytes || bytesRead + file.Length > _limits.MaximumBytes)
                        {
                            truncated = true;
                            warning = "History read byte limit reached; omitted records are unknown.";
                            continue;
                        }
                        var parsed = await ReadFramesAsync(file, hourFrames, readBudget.Token).ConfigureAwait(false);
                        bytesRead += file.Length;
                        if (!parsed) { truncated = true; warning = "Incomplete, oversized, or invalid history records were ignored."; }
                    }
                    totalRawFramesRead += hourFrames.Count;
                    if (totalRawFramesRead >= MonitoringHistoryProjection.MaximumInputFrames)
                    {
                        truncated = true;
                        warning = "History record limit reached; omitted records are unknown.";
                    }

                    var filtered = ApplyClockAmbiguityToFrames(hourFrames, query.From, query.To, activeInstanceId,
                        ambiguousFrom, ambiguousThrough, invalidBeforeEpoch, clockIsBehind, ref truncated, ref warning);
                    var normalized = filtered.OrderBy(f => f.EpochSequence)
                        .Select(f => f with { AgentInstanceId = $"{f.AgentInstanceId}:{f.EpochSequence}" })
                        .ToArray();
                    slots.AddRange(MonitoringHistoryRollup.FromRawFramesForResources(normalized, query, remoteHostIdentity));
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                truncated = true;
                warning = "History read time limit reached; unreturned records are unknown.";
            }

            if (clockIsBehind && ambiguousFrom is { } cf && ambiguousThrough is { } ct && query.To >= cf && query.From <= ct)
            {
                truncated = true;
                warning = "Clock changed; overlapping old-epoch observations are conservatively unknown.";
            }

            return new RollupResourceReadPlan(slots, asOf, truncated, warning, retentionTruncated);
        }
        finally { _gate.Release(); }
    }

    private (DateTimeOffset? AmbiguousFrom, DateTimeOffset? AmbiguousThrough, long InvalidBeforeEpoch, bool ClockIsBehind) ResolveClockAmbiguity()
    {
        var ambiguousFrom = _ambiguousFrom;
        var ambiguousThrough = _ambiguousThrough;
        var invalidBeforeEpoch = _invalidBeforeEpoch;
        var clockNow = _clock.GetUtcNow();
        var clockIsBehind = _highWaterAt is { } futureTime && clockNow < futureTime;
        if (clockIsBehind && _highWaterAt is { } future)
        {
            var from = clockNow - MonitoringHistoryProjection.SamplingInterval;
            ambiguousFrom = ambiguousFrom is { } earlier && earlier < from ? earlier : from;
            ambiguousThrough = ambiguousThrough is { } later && later > future ? later : future;
            invalidBeforeEpoch = checked(_epochSequence + 1);
        }
        return (ambiguousFrom, ambiguousThrough, invalidBeforeEpoch, clockIsBehind);
    }

    private List<MonitoringHistoryFrame> ApplyClockAmbiguityToFrames(
        List<MonitoringHistoryFrame> frames,
        DateTimeOffset readFrom,
        DateTimeOffset readTo,
        string activeInstanceId,
        DateTimeOffset? ambiguousFrom,
        DateTimeOffset? ambiguousThrough,
        long invalidBeforeEpoch,
        bool clockIsBehind,
        ref bool truncated,
        ref string? warning)
    {
        if (ambiguousFrom is { } clockFrom && ambiguousThrough is { } clockTo
            && readTo >= clockFrom && readFrom <= clockTo)
        {
            var removed = frames.RemoveAll(frame => frame.EpochSequence < invalidBeforeEpoch
                && frame.ObservedAt >= clockFrom && frame.ObservedAt <= clockTo);
            if (removed > 0 || clockIsBehind)
            {
                frames.Insert(0, UnknownFrame(clockFrom, activeInstanceId));
                truncated = true;
                warning = "Clock changed; overlapping old-epoch observations are conservatively unknown.";
            }
        }
        return frames;
    }

    private async Task<HistoryReadPage> ReadPageAsync(DateTimeOffset readFrom, DateTimeOffset readTo,
        DateTimeOffset asOf, string activeInstanceId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Volatile.Read(ref _pendingWriters) > 0) { throw new TimeoutException("History writer has priority over new reads."); }
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(3.5), cancellationToken).ConfigureAwait(false))
        {
            throw new TimeoutException("History reader is busy.");
        }
        var frames = new List<MonitoringHistoryFrame>();
        var truncated = false;
        var retentionTruncated = false;
        string? warning = null;
        long returnedEpoch = 0;
        try
        {
            if (Volatile.Read(ref _pendingWriters) > 0) { throw new TimeoutException("History writer has priority over queued reads."); }
            EnsureDirectory();
            var effectivePruned = _prunedThrough;
            if (_rawPrunedThrough is { } rawPruned && (effectivePruned is null || rawPruned > effectivePruned))
            {
                effectivePruned = rawPruned;
            }
            truncated = effectivePruned is { } through && readFrom < through;
            retentionTruncated = truncated;
            warning = truncated ? "Older history was removed by retention/capacity; missing time is unknown." : null;
            using var readBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readBudget.CancelAfter(TimeSpan.FromSeconds(5));
            long bytesRead = 0;
            var files = OwnedFiles().Where(file => file.Hour <= readTo
                && file.Hour.AddHours(1) > readFrom - MonitoringHistoryProjection.SamplingInterval)
                .OrderByDescending(file => file.Hour).ThenByDescending(file => file.Path, StringComparer.Ordinal).ToArray();
            try
            {
                foreach (var file in files)
                {
                    VerifyFile(file.Path);
                    if (file.Length > _limits.SegmentBytes || bytesRead + file.Length > _limits.MaximumBytes)
                    {
                        truncated = true;
                        warning = "History read byte limit reached; omitted records are unknown.";
                        continue;
                    }
                    var parsed = await ReadFramesAsync(file, frames, readBudget.Token).ConfigureAwait(false);
                    bytesRead += file.Length;
                    if (!parsed) { truncated = true; warning = "Incomplete, oversized, or invalid history records were ignored."; }
                    if (frames.Count >= MonitoringHistoryProjection.MaximumInputFrames)
                    {
                        truncated = true;
                        warning = "History record limit reached; omitted records are unknown.";
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                truncated = true;
                warning = "History read time limit reached; unreturned records are unknown.";
            }
            var (ambiguousFrom, ambiguousThrough, invalidBeforeEpoch, clockIsBehind) = ResolveClockAmbiguity();
            ApplyClockAmbiguityToFrames(frames, readFrom, readTo, activeInstanceId,
                ambiguousFrom, ambiguousThrough, invalidBeforeEpoch, clockIsBehind, ref truncated, ref warning);
            if (_highWaterAt is { } attempted && attempted >= readFrom - MonitoringHistoryProjection.SamplingInterval
                && attempted <= readTo && !frames.Any(frame => frame.ObservedAt == attempted))
            {
                frames.Insert(0, UnknownFrame(attempted, activeInstanceId));
                truncated = true;
                warning ??= "An attempted history append is missing; its interval is unknown.";
            }
            returnedEpoch = _epochSequence;
        }
        finally { _gate.Release(); }
        // Projection is CPU-only and must not block the next durable sample. Higher epochs
        // win equal timestamps; a clock correction must not let older wall-time data win.
        return new HistoryReadPage(frames.OrderBy(frame => frame.EpochSequence)
                .Select(frame => frame with { AgentInstanceId = $"{frame.AgentInstanceId}:{frame.EpochSequence}" }),
            asOf, $"{activeInstanceId}:{returnedEpoch}", truncated, warning, retentionTruncated);
    }

    private sealed record HistoryReadPage(IEnumerable<MonitoringHistoryFrame> Frames, DateTimeOffset AsOf,
        string ActiveInstanceId, bool Truncated, string? Warning, bool RetentionTruncated);
    private sealed record RollupHealthReadPlan(IReadOnlyList<MonitoringHistoryRollup.HourHealthContribution> Hours,
        DateTimeOffset AsOf, string ActiveInstanceId, bool Truncated, string? Warning, bool RetentionTruncated);
    private sealed record RollupResourceReadPlan(IReadOnlyList<RollupResourceSlot> Slots,
        DateTimeOffset AsOf, bool Truncated, string? Warning, bool RetentionTruncated);

    private MonitoringHistoryFrame UnknownFrame(DateTimeOffset at, string instanceId) =>
        new(1, _rootId, instanceId, at, [], _epochSequence);

    private async Task<bool> ReadFramesAsync(OwnedFile file, List<MonitoringHistoryFrame> frames, CancellationToken cancellationToken)
    {
        var expectedLength = (int)file.Length;
        var rented = expectedLength > 0 ? ArrayPool<byte>.Shared.Rent(expectedLength) : [];
        try
        {
            var totalRead = 0;
            await using (var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (totalRead < expectedLength)
                {
                    var count = await input.ReadAsync(rented.AsMemory(totalRead, expectedLength - totalRead), cancellationToken).ConfigureAwait(false);
                    if (count == 0) { break; }
                    totalRead += count;
                }
            }

            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(rented.AsSpan(0, totalRead), hash);
            if (_segmentCache.TryGetValue(file.Path, out var cached)
                && totalRead == expectedLength
                && cached.ContentHash.AsSpan().SequenceEqual(hash))
            {
                _segmentLru.Remove(cached.LruNode);
                _segmentLru.AddFirst(cached.LruNode);
                AppendBounded(frames, cached.Frames);
                return cached.Valid;
            }

            var segmentFrames = new List<MonitoringHistoryFrame>();
            bool valid;
            int cacheByteWeight;
            if (file.IsCompressed)
            {
                if (totalRead != expectedLength || !TryDecompressBounded(rented.AsSpan(0, totalRead), _limits.SegmentBytes, out var plainBytes))
                {
                    valid = false;
                    cacheByteWeight = totalRead;
                }
                else
                {
                    valid = ParseSegment(plainBytes, plainBytes.Length, file, segmentFrames);
                    cacheByteWeight = plainBytes.Length;
                }
            }
            else
            {
                valid = ParseSegment(rented.AsSpan(0, totalRead), expectedLength, file, segmentFrames);
                cacheByteWeight = totalRead;
            }

            var materialized = segmentFrames.ToArray();
            if (totalRead == expectedLength && materialized.Length < MonitoringHistoryProjection.MaximumInputFrames)
            {
                CacheSegment(file.Path, hash.ToArray(), cacheByteWeight, materialized, valid);
            }
            AppendBounded(frames, materialized);
            return valid;
        }
        finally
        {
            if (rented.Length > 0) { ArrayPool<byte>.Shared.Return(rented); }
        }
    }

    private static bool TryDecompressBounded(ReadOnlySpan<byte> compressed, int maximumBytes, out byte[] plain)
    {
        plain = [];
        try
        {
            using var source = new MemoryStream(compressed.ToArray(), writable: false);
            using var gzip = new GZipStream(source, CompressionMode.Decompress);
            using var output = new MemoryStream(Math.Min(maximumBytes, Math.Max(4096, compressed.Length * 8)));
            var buffer = ArrayPool<byte>.Shared.Rent(16384);
            try
            {
                int read;
                while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > maximumBytes)
                    {
                        return false;
                    }
                    output.Write(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            if (output.Length == 0)
            {
                return false;
            }
            plain = output.ToArray();
            return true;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            return false;
        }
    }

    private bool ParseSegment(ReadOnlySpan<byte> bytes, int expectedLength, OwnedFile file, List<MonitoringHistoryFrame> frames)
    {
        var valid = true;
        var lastGoodIndex = -1;
        var hourStart = file.Hour.UtcDateTime;
        var hourEnd = hourStart.AddHours(1);
        var remaining = bytes;
        while (!remaining.IsEmpty)
        {
            var newline = remaining.IndexOf((byte)'\n');
            if (newline < 0)
            {
                InvalidateAdjacentFrame(frames, lastGoodIndex);
                valid = false;
                break;
            }
            var lineSpan = remaining[..newline];
            remaining = remaining[(newline + 1)..];
            if (lineSpan.Length == 0 || lineSpan.Length + 1 > _limits.RecordBytes)
            {
                valid = false;
                InvalidateAdjacentFrame(frames, lastGoodIndex);
                continue;
            }
            try
            {
                var frame = JsonSerializer.Deserialize<MonitoringHistoryFrame>(lineSpan, AgentProtocol.JsonOptions)
                    ?? throw new JsonException("Null history record.");
                ValidateFrame(frame);
                var utc = frame.ObservedAt.UtcDateTime;
                if (utc < hourStart || utc >= hourEnd)
                {
                    throw new JsonException("History record belongs to another chunk hour.");
                }
                if (frames.Count < MonitoringHistoryProjection.MaximumInputFrames)
                {
                    lastGoodIndex = frames.Count;
                    frames.Add(InternFrame(frame));
                }
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException)
            {
                valid = false;
                InvalidateAdjacentFrame(frames, lastGoodIndex);
            }
        }
        if (bytes.Length != expectedLength)
        {
            InvalidateAdjacentFrame(frames, lastGoodIndex);
            valid = false;
        }
        return valid;
    }

    private async Task<bool> MaintainSealedArchivesAsync(string activeHourKey, CancellationToken cancellationToken)
    {
        var rawFiles = OwnedFiles();
        var existingRollups = OwnedRollups().ToDictionary(r => r.Hour, r => r);
        var partiallyPrunedHours = new HashSet<DateTimeOffset>();
        foreach (var group in rawFiles.GroupBy(file => file.Hour))
        {
            if (!existingRollups.TryGetValue(group.Key, out var existing)) { continue; }
            var sources = group.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
            var summary = await TryReadValidRollupAsync(existing, sources, _invalidBeforeEpoch, cancellationToken).ConfigureAwait(false);
            if (summary is not null && summary.SourceFiles.Count > sources.Length) { partiallyPrunedHours.Add(group.Key); }
        }
        var compressed = 0;
        var hasMoreCompression = false;
        foreach (var file in rawFiles.OrderBy(f => f.Hour).ThenBy(f => f.Path, StringComparer.Ordinal))
        {
            if (file.IsCompressed || file.Path == _currentFile || file.Length < CompressionThresholdBytes
                || partiallyPrunedHours.Contains(file.Hour)) { continue; }
            if (compressed >= MaximumMaintenanceSegmentsPerAppend)
            {
                hasMoreCompression = true;
                break;
            }
            await CompressSegmentAsync(file, cancellationToken).ConfigureAwait(false);
            compressed++;
        }

        // Refresh file view after compression so rollups record the compressed source filenames.
        rawFiles = OwnedFiles();
        var activeHour = DateTimeOffset.ParseExact(activeHourKey, "yyyyMMddHH", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        var built = 0;
        var hasMoreRollups = false;
        foreach (var group in rawFiles.GroupBy(f => f.Hour).OrderBy(g => g.Key))
        {
            var hour = group.Key;
            if (hour >= activeHour) { continue; }
            if (_ambiguousFrom is { } af && _ambiguousThrough is { } at && hour.AddHours(1) >= af && hour <= at) { continue; }
            var hourFiles = group.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
            if (hourFiles.Any(f => f.Path == _currentFile)) { continue; }

            var expectedSources = hourFiles.Select(f => new RollupSourceFile(Path.GetFileName(f.Path), f.Length, f.LastWriteUtcTicks)).ToArray();
            if (existingRollups.TryGetValue(hour, out var existing))
            {
                var cached = await TryReadValidRollupAsync(existing, hourFiles, _invalidBeforeEpoch, cancellationToken).ConfigureAwait(false);
                if (cached is not null) { continue; }
            }

            if (built >= MaximumMaintenanceRollupsPerAppend)
            {
                hasMoreRollups = true;
                break;
            }
            await BuildAndSaveRollupAsync(hour, hourFiles, expectedSources, cancellationToken).ConfigureAwait(false);
            built++;
        }

        return hasMoreCompression || hasMoreRollups;
    }

    private async Task CompressSegmentAsync(OwnedFile file, CancellationToken cancellationToken)
    {
        VerifyFile(file.Path);
        if (!File.Exists(file.Path)) { return; }
        var target = file.Path + ".gz";
        var temporary = target + $".{Guid.NewGuid():N}.tmp";
        try
        {
            VerifyFile(temporary);
            VerifyFile(target);
            await using (var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 32768, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
                {
                    await input.CopyToAsync(gzip, 65536, cancellationToken).ConfigureAwait(false);
                }
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, target, overwrite: true);
            File.Delete(file.Path);
            RemoveCachedSegment(file.Path);
        }
        finally
        {
            VerifyFile(temporary);
            if (File.Exists(temporary)) { File.Delete(temporary); }
        }
    }

    private async Task BuildAndSaveRollupAsync(
        DateTimeOffset hour,
        OwnedFile[] hourFiles,
        RollupSourceFile[] expectedSources,
        CancellationToken cancellationToken)
    {
        var frames = new List<MonitoringHistoryFrame>();
        var valid = true;
        foreach (var file in hourFiles)
        {
            VerifyFile(file.Path);
            if (!File.Exists(file.Path) || file.Length > _limits.SegmentBytes) { valid = false; continue; }
            if (!await ReadFramesAsync(file, frames, cancellationToken).ConfigureAwait(false))
            {
                valid = false;
            }
        }

        var rollup = MonitoringHistoryRollup.Build(_rootId, hour, expectedSources, valid, frames);
        var hourKey = hour.UtcDateTime.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);
        var target = Path.Combine(_directory, $"rollup-v1-{hourKey}.json.gz");
        var temporary = target + $".{Guid.NewGuid():N}.tmp";
        try
        {
            VerifyFile(temporary);
            VerifyFile(target);
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(rollup, AgentProtocol.JsonOptions);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 16384, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
                {
                    await gzip.WriteAsync(jsonBytes, cancellationToken).ConfigureAwait(false);
                }
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, target, overwrite: true);
            RemoveCachedRollup(target);
        }
        finally
        {
            VerifyFile(temporary);
            if (File.Exists(temporary)) { File.Delete(temporary); }
        }
    }

    private async Task<HourlyRollup?> TryReadValidRollupAsync(
        OwnedRollup rollupFile,
        OwnedFile[]? currentRawFiles,
        long invalidBeforeEpoch,
        CancellationToken cancellationToken)
    {
        VerifyFile(rollupFile.Path);
        if (!File.Exists(rollupFile.Path) || rollupFile.Length <= 0 || rollupFile.Length > _limits.SegmentBytes)
        {
            return null;
        }
        var expectedLength = (int)rollupFile.Length;
        var rented = ArrayPool<byte>.Shared.Rent(expectedLength);
        try
        {
            var totalRead = 0;
            await using (var input = new FileStream(rollupFile.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                16384, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (totalRead < expectedLength)
                {
                    var count = await input.ReadAsync(rented.AsMemory(totalRead, expectedLength - totalRead), cancellationToken).ConfigureAwait(false);
                    if (count == 0) { break; }
                    totalRead += count;
                }
            }
            if (totalRead != expectedLength) { return null; }

            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(rented.AsSpan(0, totalRead), hash);
            HourlyRollup? rollup = null;
            if (_rollupCache.TryGetValue(rollupFile.Path, out var cached)
                && cached.ContentHash.AsSpan().SequenceEqual(hash))
            {
                _rollupLru.Remove(cached.LruNode);
                _rollupLru.AddFirst(cached.LruNode);
                rollup = cached.Rollup;
            }
            else
            {
                if (!TryDecompressBounded(rented.AsSpan(0, totalRead), MaximumRollupDecompressedBytes, out var plainBytes))
                {
                    return null;
                }
                try
                {
                    rollup = JsonSerializer.Deserialize<HourlyRollup>(plainBytes, AgentProtocol.JsonOptions);
                }
                catch (JsonException)
                {
                    return null;
                }
            if (rollup is null || rollup.SchemaVersion != MonitoringHistoryRollup.CurrentSchemaVersion
                    || !string.Equals(rollup.RootId, _rootId, StringComparison.Ordinal)
                    || rollup.HourUtc != rollupFile.Hour || !ValidRollupStructure(rollup))
                {
                    return null;
                }
                CacheRollup(rollupFile.Path, hash.ToArray(), rollup);
            }

            if (rollup.MinEpoch < invalidBeforeEpoch && _ambiguousFrom is { } af && _ambiguousThrough is { } at
                && rollup.HourUtc.AddHours(1) >= af && rollup.HourUtc <= at)
            {
                return null;
            }

            // A crash during whole-hour pruning can leave a subset of sources. Every
            // surviving source must match, but absent sources are already represented.
            if (currentRawFiles is { Length: > 0 })
            {
                for (var i = 0; i < currentRawFiles.Length; i++)
                {
                    var source = rollup.SourceFiles.FirstOrDefault(source => source.Name == Path.GetFileName(currentRawFiles[i].Path));
                    if (source is null || source.Length != currentRawFiles[i].Length
                        || (source.LastWriteUtcTicks != 0 && source.LastWriteUtcTicks != currentRawFiles[i].LastWriteUtcTicks))
                    {
                        return null;
                    }
                }
            }

            return rollup;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool ValidRollupStructure(HourlyRollup rollup)
    {
        var end = rollup.HourUtc.AddHours(1);
        bool At(DateTimeOffset? at) => at is null || at >= rollup.HourUtc && at < end;
        static bool Metric(RollupMetricAggregate? metric) => metric is null
            || metric.Count is >= 0 and <= MonitoringHistoryProjection.MaximumInputFrames
                && double.IsFinite(metric.Sum) && metric.Sum >= 0;
        bool Slots(IReadOnlyList<RollupResourceSlot>? slots) => slots is not null && slots.Count <= MonitoringHistoryRollup.SlotsPerHour
            && slots.All(slot => slot is not null && slot.SlotIndex is >= 0 and < MonitoringHistoryRollup.SlotsPerHour
                && At(slot.FirstAt) && At(slot.LastAt) && slot.FirstAt <= slot.LastAt
                && slot.SampleCount is >= 0 and <= MonitoringHistoryProjection.MaximumInputFrames
                && Metric(slot.Cpu) && Metric(slot.Memory) && Metric(slot.DiskRead) && Metric(slot.DiskWrite) && Metric(slot.NetRecv) && Metric(slot.NetSend));
        return rollup.SourceFiles is not null && rollup.SourceFiles.All(source => source is not null && source.Length >= 0
                && source.Name is not null && FilePattern.IsMatch(source.Name))
            && rollup.MinEpoch >= 0 && rollup.MaxEpoch >= rollup.MinEpoch
            && At(rollup.FirstFrameAt) && At(rollup.LastFrameAt) && rollup.FirstFrameAt <= rollup.LastFrameAt
            && Slots(rollup.HostSlots) && rollup.RemoteHosts is not null
            && rollup.RemoteHosts.All(remote => remote is not null && remote.HostId is not null && remote.HostIdentity is not null && Slots(remote.Slots))
            && rollup.Tasks is not null && rollup.Tasks.All(task => task is not null && task.TaskName is not null && task.TaskIdentity is not null
                && At(task.FirstObservedAt) && At(task.LastObservedAt) && task.Intervals is not null
                && task.Intervals.All(interval => interval is not null && interval.From >= rollup.HourUtc && interval.To <= end
                    && interval.From < interval.To && interval.Health is ObservationHealth.Healthy or ObservationHealth.Fault)
                && task.HealthSlots is not null && task.HealthSlots.Count <= MonitoringHistoryRollup.SlotsPerHour
                && task.HealthSlots.All(slot => slot is not null && slot.SlotIndex is >= 0 and < MonitoringHistoryRollup.SlotsPerHour
                    && new[] { slot.HealthySeconds, slot.FaultSeconds, slot.CpuWeighted, slot.CpuSeconds,
                        slot.MemoryPctWeighted, slot.MemoryPctSeconds, slot.WorkingSetWeighted, slot.WorkingSetSeconds }.All(value => double.IsFinite(value) && value >= 0)
                    && slot.HealthySeconds + slot.FaultSeconds <= MonitoringHistoryRollup.SlotDuration.TotalSeconds)
                && (task.Tail is null || At(task.Tail.At)) && Slots(task.ResourceSlots));
    }

    private void DeleteOverlappingRollups(DateTimeOffset from, DateTimeOffset to)
    {
        foreach (var rollup in OwnedRollups())
        {
            if (rollup.Hour.AddHours(1) >= from && rollup.Hour <= to)
            {
                VerifyFile(rollup.Path);
                if (File.Exists(rollup.Path)) { File.Delete(rollup.Path); }
                RemoveCachedRollup(rollup.Path);
            }
        }
    }

    private static void AppendBounded(List<MonitoringHistoryFrame> target, MonitoringHistoryFrame[] source)
    {
        var remaining = MonitoringHistoryProjection.MaximumInputFrames - target.Count;
        if (remaining <= 0 || source.Length == 0) { return; }
        if (source.Length <= remaining)
        {
            target.AddRange(source);
            return;
        }
        for (var i = 0; i < remaining; i++)
        {
            target.Add(source[i]);
        }
    }

    private static void InvalidateAdjacentFrame(List<MonitoringHistoryFrame> frames, int index)
    {
        if (index < 0) { return; }
        var frame = frames[index];
        frames[index] = frame with
        {
            Host = null,
            RemoteHosts = null,
            Tasks = frame.Tasks.Select(task => task with
            {
                Health = ObservationHealth.Unknown, CpuPercent = null, WorkingSetBytes = null, PhysicalMemoryBytes = null,
            }).ToArray(),
        };
    }

    private async Task PruneAsync(int incomingBytes, int incomingFiles, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var rawFiles = OwnedFiles().OrderBy(file => file.Hour > now ? 0 : 1)
            .ThenBy(file => file.Hour).ThenBy(file => file.Path, StringComparer.Ordinal).ToList();
        var rollupFiles = OwnedRollups().OrderBy(file => file.Hour > now ? 0 : 1)
            .ThenBy(file => file.Hour).ThenBy(file => file.Path, StringComparer.Ordinal).ToList();

        var total = rawFiles.Sum(file => file.Length) + rollupFiles.Sum(file => file.Length);
        var count = rawFiles.Count + rollupFiles.Count;
        var rawVictims = new List<OwnedFile>();
        var rollupVictims = new List<OwnedRollup>();
        var cutoff = now - MonitoringHistoryProjection.MaximumWindow;

        // Pass 1: remove expired (> 30 days) or future-clock (> now + 1h) rollups and raw segments.
        foreach (var rollup in rollupFiles.ToArray())
        {
            if (rollup.Hour > now.AddHours(1) || rollup.Hour.AddHours(1) <= cutoff)
            {
                rollupVictims.Add(rollup);
                rollupFiles.Remove(rollup);
                total -= rollup.Length;
                count--;
            }
        }
        foreach (var file in rawFiles.ToArray())
        {
            if (file.Path == _currentFile) { continue; }
            if (file.Hour > now.AddHours(1) || file.Hour.AddHours(1) <= cutoff)
            {
                rawVictims.Add(file);
                rawFiles.Remove(file);
                total -= file.Length;
                count--;
            }
        }

        // Remove a complete hour only after verifying its durable summary. Partial source
        // deletion invalidates source fingerprints and can overwrite a complete rollup on restart.
        var survivingRollupHours = rollupFiles.Select(r => r.Hour).ToHashSet();
        var rawOnlyPrunedThrough = _rawPrunedThrough;
        foreach (var group in rawFiles.GroupBy(file => file.Hour).ToArray())
        {
            if (total + incomingBytes <= _limits.MaximumBytes && count + incomingFiles <= _limits.MaximumFiles) { break; }
            var hourFiles = group.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
            if (hourFiles.Any(file => file.Path == _currentFile)) { continue; }
            if (ArchivingEnabled)
            {
                // An hour still receiving observations must never be summarized as sealed.
                if (_highWaterAt is { } high && group.Key >= TruncateToHour(high)) { continue; }
                var existing = rollupFiles.FirstOrDefault(file => file.Hour == group.Key);
                var summary = existing is null ? null
                    : await TryReadValidRollupAsync(existing, hourFiles, _invalidBeforeEpoch, cancellationToken).ConfigureAwait(false);
                if (summary is not { Valid: true })
                {
                    var sources = hourFiles.Select(file => new RollupSourceFile(Path.GetFileName(file.Path), file.Length, file.LastWriteUtcTicks)).ToArray();
                    await BuildAndSaveRollupAsync(group.Key, hourFiles, sources, cancellationToken).ConfigureAwait(false);
                    var replacement = OwnedRollups().Single(file => file.Hour == group.Key);
                    if (existing is not null) { total -= existing.Length; count--; rollupFiles.Remove(existing); }
                    total += replacement.Length; count++; rollupFiles.Add(replacement);
                    summary = await TryReadValidRollupAsync(replacement, hourFiles, _invalidBeforeEpoch, cancellationToken).ConfigureAwait(false);
                }
                // Corrupt/oversized sources cannot justify deleting the original bytes.
                if (summary is not { Valid: true }) { continue; }
                survivingRollupHours.Add(group.Key);
            }
            foreach (var file in hourFiles)
            {
                rawVictims.Add(file);
                rawFiles.Remove(file);
                total -= file.Length;
                count--;
            }
            if (survivingRollupHours.Contains(group.Key))
            {
                var hourEnd = group.Key.AddHours(1);
                if (rawOnlyPrunedThrough is null || hourEnd > rawOnlyPrunedThrough) { rawOnlyPrunedThrough = hourEnd; }
            }
        }

        // Pass 3: if still over budget after raw pruning, prune oldest rollups too.
        foreach (var rollup in rollupFiles.OrderBy(file => file.Hour).ToArray())
        {
            if (total + incomingBytes <= _limits.MaximumBytes && count + incomingFiles <= _limits.MaximumFiles) { break; }
            rollupVictims.Add(rollup);
            rollupFiles.Remove(rollup);
            survivingRollupHours.Remove(rollup.Hour);
            total -= rollup.Length;
            count--;
        }

        if (total + incomingBytes > _limits.MaximumBytes || count + incomingFiles > _limits.MaximumFiles)
        {
            throw new IOException("History storage capacity is exhausted.");
        }
        if (rawVictims.Count == 0 && rollupVictims.Count == 0) { return; }

        DateTimeOffset? latestFullyPruned = _prunedThrough;
        foreach (var file in rawVictims)
        {
            if (survivingRollupHours.Contains(file.Hour)) { continue; }
            var hourEnd = file.Hour.AddHours(1);
            if (latestFullyPruned is null || hourEnd > latestFullyPruned) { latestFullyPruned = hourEnd; }
        }
        foreach (var rollup in rollupVictims)
        {
            var hourEnd = rollup.Hour.AddHours(1);
            if (latestFullyPruned is null || hourEnd > latestFullyPruned) { latestFullyPruned = hourEnd; }
        }

        await SaveMarkerAsync(new PrunedMarker(1, _rootId, latestFullyPruned, _highWaterAt, _ambiguousFrom, _ambiguousThrough,
            _epochSequence, _invalidBeforeEpoch, rawOnlyPrunedThrough), cancellationToken).ConfigureAwait(false);
        foreach (var file in rawVictims)
        {
            VerifyFile(file.Path);
            if (File.Exists(file.Path)) { File.Delete(file.Path); }
            RemoveCachedSegment(file.Path);
        }
        foreach (var rollup in rollupVictims)
        {
            VerifyFile(rollup.Path);
            if (File.Exists(rollup.Path)) { File.Delete(rollup.Path); }
            RemoveCachedRollup(rollup.Path);
        }
    }

    private async Task SaveMarkerAsync(PrunedMarker marker, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (marker.Through is { } through && through > now) { marker = marker with { Through = now }; }
        if (marker.RawThrough is { } rawThrough && rawThrough > now) { marker = marker with { RawThrough = now }; }
        var temporary = Path.Combine(_directory, $"pruned-v1.{Guid.NewGuid():N}.tmp");
        try
        {
            VerifyFile(temporary);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(output, marker, AgentProtocol.JsonOptions, cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            var target = Path.Combine(_directory, "pruned-v1.json");
            VerifyFile(target);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temporary, target, overwrite: true);
                    break;
                }
                catch (Exception exception) when (attempt < 5 && exception is UnauthorizedAccessException or IOException)
                {
                    await Task.Delay(15 * (attempt + 1), cancellationToken).ConfigureAwait(false);
                }
            }
            _prunedThrough = marker.Through;
            _rawPrunedThrough = marker.RawThrough;
            _highWaterAt = marker.HighWaterAt;
            _ambiguousFrom = marker.AmbiguousFrom;
            _ambiguousThrough = marker.AmbiguousThrough;
            _epochSequence = marker.EpochSequence;
            _invalidBeforeEpoch = marker.InvalidBeforeEpoch;
        }
        finally
        {
            VerifyFile(temporary);
            if (File.Exists(temporary)) { File.Delete(temporary); }
        }
    }

    private List<OwnedFile> OwnedFiles()
    {
        var files = new List<OwnedFile>();
        foreach (var path in EnumerateFiles())
        {
            var match = FilePattern.Match(Path.GetFileName(path));
            if (!match.Success) { continue; }
            if (!DateTimeOffset.TryParseExact(match.Groups[1].Value, "yyyyMMddHH", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var hour))
            {
                throw new IOException("History chunk has an invalid hour.");
            }
            VerifyFile(path);
            var info = new FileInfo(path);
            files.Add(new OwnedFile(path, hour, info.Length, match.Groups[3].Success, info.LastWriteTimeUtc.Ticks));
        }
        return files;
    }

    private List<OwnedRollup> OwnedRollups()
    {
        var rollups = new List<OwnedRollup>();
        foreach (var path in EnumerateFiles())
        {
            var match = RollupPattern.Match(Path.GetFileName(path));
            if (!match.Success) { continue; }
            if (!DateTimeOffset.TryParseExact(match.Groups[1].Value, "yyyyMMddHH", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var hour))
            {
                throw new IOException("History rollup has an invalid hour.");
            }
            VerifyFile(path);
            rollups.Add(new OwnedRollup(path, hour, new FileInfo(path).Length));
        }
        return rollups;
    }

    private IEnumerable<string> EnumerateFiles()
    {
        var count = 0;
        foreach (var path in Directory.EnumerateFiles(_directory, "*", SearchOption.TopDirectoryOnly))
        {
            if (++count > 8192) { throw new IOException("History directory entry limit reached."); }
            yield return path;
        }
    }

    private static DateTimeOffset TruncateToHour(DateTimeOffset value)
    {
        var utc = value.UtcDateTime;
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }

    private void EnsureDirectory()
    {
        var current = _root;
        foreach (var component in new[] { ".autorun-state", _userKey, "monitoring", _rootId })
        {
            current = Path.Combine(current, component);
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException("History state directory must not be a reparse point.");
            }
            Directory.CreateDirectory(current);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException("History state directory changed into a reparse point.");
            }
        }
    }

    private void VerifyFile(string path)
    {
        // Public operations verify the ancestor chain once while owning the gate;
        // per-entry checks must not re-create/stat that same chain hundreds of times.
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), _directory, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("History file is outside its owned directory.");
        }
        try
        {
            // File.Exists follows links and is false for a dangling link; inspect the entry itself.
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                throw new UnauthorizedAccessException("History files must be regular non-reparse files.");
            }
        }
        catch (FileNotFoundException) { }
    }

    private void ValidateFrame(MonitoringHistoryFrame frame)
    {
        // Every valid row already carries a 64-byte identity. Keep a defensive parse
        // bound, but let the existing record-byte budget admit all fitting tasks.
        if (frame.SchemaVersion != 1 || frame.RootId != _rootId || !Guid.TryParseExact(frame.AgentInstanceId, "N", out _)
            || frame.EpochSequence < 0 || frame.EpochSequence > _epochSequence
            || frame.Tasks is null || frame.Tasks.Count > _limits.RecordBytes / 64)
        {
            throw new ArgumentException("Invalid history frame identity/schema/task count.");
        }
        if (!ValidHostSample(frame.Host))
        {
            throw new ArgumentException("Invalid history host observation.");
        }
        if (frame.RemoteHosts is { } remoteHosts)
        {
            if (remoteHosts.Count > 256) { throw new ArgumentException("Invalid history remote host count."); }
            var remoteIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var remote in remoteHosts)
            {
                if (remote is null || string.IsNullOrWhiteSpace(remote.HostId) || remote.HostId.Length > 256
                    || remote.HostId.Any(character => char.IsControl(character) || char.IsWhiteSpace(character))
                    || !remoteIds.Add(remote.HostId)
                    || remote.HostIdentity is null || remote.HostIdentity.Length != 64
                    || remote.HostIdentity.Any(character => !char.IsAsciiHexDigitLower(character))
                    || remote.SessionEpoch < 0
                    || !ValidHostSample(remote.Host))
                {
                    throw new ArgumentException("Invalid history remote host observation.");
                }
            }
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in frame.Tasks)
        {
            if (task is null || string.IsNullOrWhiteSpace(task.TaskName) || task.TaskName.Length > 512
                || !names.Add(task.TaskName) || task.TaskIdentity is null || task.TaskIdentity.Length != 64
                || task.TaskIdentity.Any(character => !char.IsAsciiHexDigitLower(character)) || !Enum.IsDefined(task.Health)
                || task.CpuPercent is { } cpu && (!double.IsFinite(cpu) || cpu is < 0 or > 100)
                || task.WorkingSetBytes is < 0 || task.PhysicalMemoryBytes is < 0
                || InvalidRate(task.DiskReadBytesPerSecond) || InvalidRate(task.DiskWriteBytesPerSecond)
                || InvalidRate(task.NetworkReceiveBytesPerSecond) || InvalidRate(task.NetworkSendBytesPerSecond)
                || task.ResourceIdentity is { } resourceIdentity && (resourceIdentity.Length != 64
                    || resourceIdentity.Any(character => !char.IsAsciiHexDigitLower(character)))
                || task.ValidUntil is { } until && (until < frame.ObservedAt || until > frame.ObservedAt + MonitoringHistoryProjection.SamplingInterval))
            {
                throw new ArgumentException("Invalid history task observation.");
            }
        }
    }

    private static bool ValidHostSample(HostHistorySample? sample) => sample is null ||
        !((sample.CpuPercent is { } hostCpu && (!double.IsFinite(hostCpu) || hostCpu is < 0 or > 100))
        || sample.MemoryUsedBytes is < 0 || sample.PhysicalMemoryBytes is < 0
        || (sample.MemoryUsedBytes is { } used && sample.PhysicalMemoryBytes is { } total && used > total)
        || InvalidRate(sample.DiskReadBytesPerSecond) || InvalidRate(sample.DiskWriteBytesPerSecond)
        || InvalidRate(sample.NetworkReceiveBytesPerSecond) || InvalidRate(sample.NetworkSendBytesPerSecond));

    private static bool InvalidRate(double? value) => value is { } rate && (!double.IsFinite(rate) || rate < 0);

    private void CacheSegment(string path, byte[] hash, int rawBytes, MonitoringHistoryFrame[] frames, bool valid)
    {
        RemoveCachedSegment(path);
        while (_segmentLru.Last is { } oldest
            && (_segmentCache.Count >= MaximumCachedSegments
                || (_segmentCache.Count >= MinimumRetainedSegments
                    && _cachedSegmentBytes + rawBytes > MaximumCachedSegmentBytes)))
        {
            RemoveCachedSegment(oldest.Value);
        }

        var node = _segmentLru.AddFirst(path);
        _segmentCache[path] = new CachedSegment(hash, rawBytes, frames, valid, node);
        _cachedSegmentBytes += rawBytes;
    }

    private void RemoveCachedSegment(string path)
    {
        if (!_segmentCache.Remove(path, out var existing))
        {
            return;
        }

        _segmentLru.Remove(existing.LruNode);
        _cachedSegmentBytes = Math.Max(0, _cachedSegmentBytes - existing.RawBytes);
    }

    private void CacheRollup(string path, byte[] hash, HourlyRollup rollup)
    {
        RemoveCachedRollup(path);
        while (_rollupLru.Last is { } oldest && _rollupCache.Count >= MaximumCachedRollups)
        {
            RemoveCachedRollup(oldest.Value);
        }
        var node = _rollupLru.AddFirst(path);
        _rollupCache[path] = new CachedRollup(hash, rollup, node);
    }

    private void RemoveCachedRollup(string path)
    {
        if (!_rollupCache.Remove(path, out var existing))
        {
            return;
        }
        _rollupLru.Remove(existing.LruNode);
    }

    private MonitoringHistoryFrame InternFrame(MonitoringHistoryFrame frame)
    {
        var tasks = frame.Tasks;
        if (tasks.Count > 0)
        {
            var internedTasks = new TaskHistorySample[tasks.Count];
            for (var i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                internedTasks[i] = task with
                {
                    TaskName = Intern(task.TaskName),
                    TaskIdentity = Intern(task.TaskIdentity),
                    ResourceIdentity = InternOrNull(task.ResourceIdentity),
                };
            }
            tasks = internedTasks;
        }

        var remotes = frame.RemoteHosts;
        if (remotes is { Count: > 0 })
        {
            var internedRemotes = new RemoteHostHistorySample[remotes.Count];
            for (var i = 0; i < remotes.Count; i++)
            {
                var remote = remotes[i];
                internedRemotes[i] = remote with
                {
                    HostId = Intern(remote.HostId),
                    HostIdentity = Intern(remote.HostIdentity),
                };
            }
            remotes = internedRemotes;
        }

        return frame with
        {
            RootId = Intern(frame.RootId),
            AgentInstanceId = Intern(frame.AgentInstanceId),
            Tasks = tasks,
            RemoteHosts = remotes,
        };
    }

    private string Intern(string value)
    {
        if (_internPool.TryGetValue(value, out var interned))
        {
            return interned;
        }
        if (_internPool.Count < MaximumInternPoolEntries)
        {
            _internPool[value] = value;
        }
        return value;
    }

    private string? InternOrNull(string? value) => value is null ? null : Intern(value);

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        _segmentCache.Clear();
        _segmentLru.Clear();
        _rollupCache.Clear();
        _rollupLru.Clear();
        _internPool.Clear();
        _cachedSegmentBytes = 0;
        _writerLease.Dispose();
        _gate.Dispose();
    }

    private sealed record CachedSegment(byte[] ContentHash, int RawBytes, MonitoringHistoryFrame[] Frames, bool Valid, LinkedListNode<string> LruNode);
    private sealed record CachedRollup(byte[] ContentHash, HourlyRollup Rollup, LinkedListNode<string> LruNode);
    private sealed record OwnedFile(string Path, DateTimeOffset Hour, long Length, bool IsCompressed, long LastWriteUtcTicks);
    private sealed record OwnedRollup(string Path, DateTimeOffset Hour, long Length);
    private sealed record PrunedMarker(int SchemaVersion, string RootId, DateTimeOffset? Through,
        DateTimeOffset? HighWaterAt = null, DateTimeOffset? AmbiguousFrom = null, DateTimeOffset? AmbiguousThrough = null,
        long EpochSequence = 0, long InvalidBeforeEpoch = 0, DateTimeOffset? RawThrough = null);
}
