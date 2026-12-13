using System.Globalization;
using SystemAutorun.Core.Models;

namespace SystemAutorun.App.Services;

internal static class HistoryCoverageFormatter
{
    internal static bool HasAlert(HistoryCoverage? coverage, bool truncated, string? warning)
    {
        if (coverage is not null)
        {
            return coverage.RetentionTruncated
                || (truncated && !coverage.RetentionTruncated)
                || !string.IsNullOrWhiteSpace(warning);
        }

        return !string.IsNullOrWhiteSpace(warning);
    }

    internal static string FormatConciseSummary(
        HistoryCoverage? coverage,
        DateTimeOffset? fallbackFirst,
        DateTimeOffset? fallbackLast,
        bool truncated,
        string? warning,
        string fallbackLabel,
        bool includeFallbackBounds = true)
    {
        var parts = new List<string>(4);
        if (coverage is not null)
        {
            if (coverage.FirstRecordAt is { } first && coverage.LastRecordAt is { } last)
            {
                parts.Add(FormatBoundsShort(first, last, coverage.BoundsAreExact));
            }
            else
            {
                parts.Add("无历史记录");
            }

            if (coverage.RetentionTruncated)
            {
                parts.Add("容量截断");
            }

            if (truncated && !coverage.RetentionTruncated)
            {
                parts.Add(LocalizeWarning(warning)?.ShortLabel ?? "部分归档异常");
            }
            else if (!coverage.RetentionTruncated && LocalizeWarning(warning) is { } localized)
            {
                parts.Add(localized.ShortLabel);
            }

            if (coverage.HasGaps && coverage.FirstRecordAt is not null)
            {
                parts.Add("含缺失时段");
            }

            if (FormatResolutionShort(coverage) is { } resolution)
            {
                parts.Add(resolution);
            }

            return string.Join(" · ", parts);
        }

        if (includeFallbackBounds && fallbackFirst is { } legacyFirst && fallbackLast is { } legacyLast)
        {
            parts.Add(FormatBoundsShort(legacyFirst, legacyLast, boundsAreExact: true));
        }
        else if (!string.IsNullOrWhiteSpace(fallbackLabel))
        {
            parts.Add(fallbackLabel);
        }

        if (LocalizeWarning(warning) is { } legacyWarning)
        {
            parts.Add(legacyWarning.ShortLabel);
        }

        return string.Join(" · ", parts);
    }

    internal static string FormatHealthState(
        HistoryCoverage? coverage,
        DateTimeOffset? fallbackFirst,
        DateTimeOffset? fallbackLast,
        bool truncated,
        string? warning)
    {
        if (coverage is null)
        {
            var text = fallbackLast is null
                ? "没有历史记录；整个窗口未知。"
                : fallbackFirst is { } first
                    ? $"实际记录 {FormatLocalSeconds(first)} 至 {FormatLocalSeconds(fallbackLast.Value)}；斜纹为未知。"
                    : $"最近记录 {FormatLocalSeconds(fallbackLast.Value)}；斜纹为未知。";
            if (truncated) { text += " 历史已截断，未返回区间仍为未知。"; }
            if (LocalizeWarning(warning) is { } legacyWarning) { text += $" {legacyWarning.Detail}"; }
            return text;
        }

        var segments = new List<string>(5);
        if (coverage.FirstRecordAt is { } covFirst && coverage.LastRecordAt is { } covLast)
        {
            segments.Add(coverage.BoundsAreExact
                ? $"实际记录 {FormatLocalSeconds(covFirst)} 至 {FormatLocalSeconds(covLast)}。"
                : $"归档记录范围 {FormatLocalSeconds(covFirst)} 至 {FormatLocalSeconds(covLast)}（边界小时含窗口外归档）。");
        }
        else
        {
            segments.Add("没有历史记录；整个窗口未知。");
        }

        segments.Add($"来源精度：{FormatResolutionDetail(coverage)}。");

        if (coverage.FirstRecordAt is not null)
        {
            segments.Add(coverage.HasGaps ? "包含未知或未记录时段，斜纹为未知。" : "斜纹为未知。");
        }

        if (coverage.RetentionTruncated)
        {
            segments.Add("请求窗口触及历史保留容量上限，早期无汇总覆盖的数据已淘汰。");
        }

        AppendWarningDetail(segments, coverage.RetentionTruncated, truncated, warning, isHealth: true);
        return string.Join(" ", segments);
    }

    internal static string FormatResourceState(
        HistoryCoverage? coverage,
        DateTimeOffset? fallbackFirst,
        DateTimeOffset? fallbackLast,
        bool truncated,
        string? warning)
    {
        if (coverage is null)
        {
            var text = fallbackFirst is { } first
                ? $"实际最早记录 {FormatLocalSeconds(first)}，最近有效记录 {FormatLocalSeconds(fallbackLast ?? first)}。"
                : "此来源尚无有效记录；不补造缺失数据。";
            if (truncated) { text += " 记录受限或截断。"; }
            if (LocalizeWarning(warning) is { } legacyWarning) { text += $" {legacyWarning.Detail}"; }
            return text;
        }

        var segments = new List<string>(5);
        if (coverage.FirstRecordAt is { } covFirst && coverage.LastRecordAt is { } covLast)
        {
            segments.Add(coverage.BoundsAreExact
                ? $"实际最早记录 {FormatLocalSeconds(covFirst)}，最近有效记录 {FormatLocalSeconds(covLast)}。"
                : $"归档记录范围 {FormatLocalSeconds(covFirst)} 至 {FormatLocalSeconds(covLast)}（边界小时含窗口外归档）。");
        }
        else
        {
            segments.Add("此来源尚无有效记录；不补造缺失数据。");
        }

        segments.Add($"来源精度：{FormatResolutionDetail(coverage)}。");

        if (coverage.HasGaps && coverage.FirstRecordAt is not null)
        {
            segments.Add("包含未采样或局部指标缺失时段，图中不补零也不跨缺口连线。");
        }

        if (coverage.RetentionTruncated)
        {
            segments.Add("请求窗口触及历史保留容量上限，早期无汇总覆盖的数据已淘汰。");
        }

        AppendWarningDetail(segments, coverage.RetentionTruncated, truncated, warning, isHealth: false);
        return string.Join(" ", segments);
    }

    internal static string FormatBoundsShort(DateTimeOffset first, DateTimeOffset last, bool boundsAreExact)
    {
        var start = first.ToLocalTime();
        var end = last.ToLocalTime();
        string range;
        if (start.Year != end.Year)
        {
            range = $"{start.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}–{end.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";
        }
        else if (start.Date == end.Date)
        {
            range = $"{start.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)}–{end.ToString("HH:mm", CultureInfo.InvariantCulture)}";
        }
        else
        {
            range = $"{start.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)}–{end.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)}";
        }

        return boundsAreExact ? $"记录 {range}" : $"归档记录范围 {range}";
    }

    internal static string? FormatResolutionShort(HistoryCoverage coverage)
    {
        if (!coverage.IsSummarized) { return null; }
        if (coverage.ResolutionSeconds >= 60 && coverage.ResolutionSeconds % 60 == 0)
        {
            return $"小时汇总({coverage.ResolutionSeconds / 60}分)";
        }

        return coverage.ResolutionSeconds > 0 ? $"小时汇总({coverage.ResolutionSeconds}秒)" : "小时汇总";
    }

    internal static string FormatResolutionDetail(HistoryCoverage coverage)
    {
        if (coverage.IsSummarized)
        {
            if (coverage.ResolutionSeconds >= 60 && coverage.ResolutionSeconds % 60 == 0)
            {
                return $"小时汇总（{coverage.ResolutionSeconds / 60}分钟均值，非整段缺失）";
            }

            return coverage.ResolutionSeconds > 0
                ? $"小时汇总（{coverage.ResolutionSeconds}秒分辨率，非整段缺失）"
                : "小时汇总（非整段缺失）";
        }

        return coverage.ResolutionSeconds > 0
            ? $"原始持久采样（{coverage.ResolutionSeconds}秒精度）"
            : "原始持久采样";
    }

    internal static (string ShortLabel, string Detail)? LocalizeWarning(string? warning)
    {
        if (string.IsNullOrWhiteSpace(warning)) { return null; }
        var text = warning.Trim();
        if (text.Contains("retention/capacity", StringComparison.OrdinalIgnoreCase))
        {
            return ("容量截断", "早期历史已按保留容量淘汰，未覆盖时段为未知。");
        }
        if (text.Contains("hourly summary is invalid", StringComparison.OrdinalIgnoreCase))
        {
            return ("汇总归档损坏", "部分小时汇总归档损坏或不可用，缺失时段为未知。");
        }
        if (text.Contains("invalid history records", StringComparison.OrdinalIgnoreCase)
            || text.Contains("corrupt", StringComparison.OrdinalIgnoreCase))
        {
            return ("部分归档损坏", "检测到损坏、不完整或超限的历史记录并已忽略。");
        }
        if (text.Contains("byte limit", StringComparison.OrdinalIgnoreCase))
        {
            return ("读取达字节上限", "历史读取达到字节上限，未读时段为未知。");
        }
        if (text.Contains("record limit", StringComparison.OrdinalIgnoreCase))
        {
            return ("读取达条数上限", "历史读取达到条数上限，未读时段为未知。");
        }
        if (text.Contains("time limit", StringComparison.OrdinalIgnoreCase))
        {
            return ("读取超时截断", "历史读取超时，未返回时段为未知。");
        }
        if (text.Contains("Clock changed", StringComparison.OrdinalIgnoreCase))
        {
            return ("时钟回拨", "系统时钟发生变更，重叠旧时段保守记为未知。");
        }

        return ("归档读取提示", text);
    }

    private static void AppendWarningDetail(List<string> segments, bool retentionTruncated, bool truncated, string? warning, bool isHealth)
    {
        if (LocalizeWarning(warning) is { } localized)
        {
            var isDuplicateRetention = retentionTruncated
                && warning is not null
                && warning.Contains("retention/capacity", StringComparison.OrdinalIgnoreCase);
            if (!isDuplicateRetention)
            {
                segments.Add(localized.Detail);
            }
            return;
        }

        if (truncated && !retentionTruncated)
        {
            segments.Add(isHealth ? "历史已截断，未返回区间仍为未知。" : "记录受限或截断，未返回区间留空。");
        }
    }

    private static string FormatLocalSeconds(DateTimeOffset value) =>
        value.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
