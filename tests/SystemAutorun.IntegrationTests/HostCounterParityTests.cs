using System.Reflection;
using SystemAutorun.Core.Models;
using SystemAutorun.Windows.Health;
using SystemAutorun.Windows.Native;

namespace SystemAutorun.IntegrationTests;

[Collection(nameof(NativeHostSamplingCollection))]
public sealed class HostCounterParityTests
{
    [Fact]
    public void NativeAdapterSelectionAndCountersMatchBracketingFrameworkReads()
    {
        var reference = typeof(HostStatusReader).GetMethod("ReadNetworks", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<IReadOnlyList<NetworkStatusSnapshot>>>();
        var before = reference();
        var actual = HostCounters.ReadNetworks();
        var after = reference();
        // A disappearing interface can legitimately trigger a full framework retry.
        if (!before.Select(Key).SequenceEqual(after.Select(Key)) || before.Count == 0) { return; }
        Assert.NotNull(actual);
        Assert.Equal(before.Select(Key), actual.Select(Key));
        for (var index = 0; index < before.Count; index++)
        {
            if (before[index].BytesReceived <= after[index].BytesReceived)
            { Assert.InRange(actual[index].BytesReceived, before[index].BytesReceived, after[index].BytesReceived); }
            if (before[index].BytesSent <= after[index].BytesSent)
            { Assert.InRange(actual[index].BytesSent, before[index].BytesSent, after[index].BytesSent); }
        }

        static (string?, string, string) Key(NetworkStatusSnapshot row) => (row.InterfaceId, row.Name, row.Address);
    }

    [Fact]
    public void AggregateCountsTrackTheProcessTable()
    {
        Assert.True(NativeMethods.TryReadProcessCounts(out var processes, out var threads));
        Assert.True(HostCounters.TryReadCounts(out var p, out var t));
        // Process and thread lifetimes can change between the two distinct OS observations.
        Assert.InRange(Math.Abs(p - processes), 0, Math.Max(20, processes / 5));
        Assert.InRange(Math.Abs(t - threads), 0, Math.Max(200, threads / 4));
    }
}
