using System.Buffers;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SystemAutorun.Core.Models;

namespace SystemAutorun.Windows.Native;

// Only totals and active IPv4 adapters are needed by the host dashboard. Query fresh counters
// on each observation without materializing all processes, threads or per-adapter DNS settings.
internal static class HostCounters
{
    internal static bool TryReadCounts(out int processes, out int threads)
    {
        processes = threads = 0;
        if (!K32GetPerformanceInfo(out var info, (uint)Marshal.SizeOf<PerformanceInformation>())
            || info.ProcessCount is 0 or > int.MaxValue || info.ThreadCount is 0 or > int.MaxValue) { return false; }
        processes = (int)info.ProcessCount;
        threads = (int)info.ThreadCount;
        return true;
    }

    internal static NetworkStatusSnapshot[]? ReadNetworks()
    {
        const uint overflow = 111;
        const uint skipAnycastMulticastDns = 0x02 | 0x04 | 0x08;
        if (IntPtr.Size != 8 || Marshal.SizeOf<InterfaceRow>() != 1352) { return null; }
        uint size = 64 * 1024;
        for (var attempt = 0; attempt < 3 && size <= 4 * 1024 * 1024; attempt++)
        {
            var buffer = ArrayPool<byte>.Shared.Rent((int)size);
            var pin = default(GCHandle);
            try
            {
                pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                var first = pin.AddrOfPinnedObject();
                size = (uint)buffer.Length;
                var status = GetAdaptersAddresses(0, skipAnycastMulticastDns, 0, first, ref size);
                if (status == overflow) { continue; }
                return status == 0 ? ReadAdapters(first) : null;
            }
            finally
            {
                if (pin.IsAllocated) { pin.Free(); }
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }
        return null;
    }

    private static NetworkStatusSnapshot[]? ReadAdapters(nint pointer)
    {
        var networks = new List<NetworkStatusSnapshot>();
        while (pointer != 0)
        {
            var adapter = Marshal.PtrToStructure<AdapterHeader>(pointer);
            if (adapter.Length < Marshal.SizeOf<AdapterHeader>()) { return null; }
            pointer = adapter.Next;
            if (adapter.Status != OperationalStatus.Up
                || adapter.Type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) { continue; }
            var address = FirstIPv4(adapter.FirstUnicast);
            if (address is null) { continue; }

            var id = Marshal.PtrToStringAnsi(adapter.Name);
            var name = Marshal.PtrToStringUni(adapter.FriendlyName);
            var row = new InterfaceRow { Index = adapter.Index };
            // The interface may have disappeared or its index may have been reassigned.
            // Fall back to a complete read rather than combine two different identities.
            if (name is null || !Guid.TryParse(id, out var guid) || GetIfEntry2(ref row) != 0
                || row.InterfaceGuid != guid || row.Status != OperationalStatus.Up) { return null; }
            networks.Add(new(name, address, (long)row.InOctets, (long)row.OutOctets, id));
        }
        return networks.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static string? FirstIPv4(nint pointer)
    {
        while (pointer != 0)
        {
            var entry = Marshal.PtrToStructure<UnicastHeader>(pointer);
            pointer = entry.Next;
            if (entry.SocketAddress == 0 || entry.SocketLength < 16
                || Marshal.ReadInt16(entry.SocketAddress) != (short)AddressFamily.InterNetwork) { continue; }
            // sockaddr_in.sin_addr is in network byte order. Windows is little-endian.
            var ip = (uint)Marshal.ReadInt32(entry.SocketAddress, 4);
            if ((ip & 0xffff) != 0xfea9) { return new IPAddress(ip).ToString(); }
        }
        return null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool K32GetPerformanceInfo(out PerformanceInformation info, uint size);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetAdaptersAddresses(uint family, uint flags, nint reserved, nint buffer, ref uint size);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfEntry2(ref InterfaceRow row);

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        internal uint Size;
        internal nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache;
        internal nuint KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        internal uint HandleCount, ProcessCount, ThreadCount;
    }

    // Prefixes of IP_ADAPTER_ADDRESSES_LH and IP_ADAPTER_UNICAST_ADDRESS_LH (iptypes.h).
    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterHeader
    {
        internal uint Length, Index;
        internal nint Next, Name, FirstUnicast, Anycast, Multicast, Dns, Suffix, Description, FriendlyName;
        internal ulong PhysicalAddress;
        internal uint PhysicalLength, Flags, Mtu;
        internal NetworkInterfaceType Type;
        internal OperationalStatus Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicastHeader
    {
        internal uint Length, Flags;
        internal nint Next, SocketAddress;
        internal int SocketLength;
    }

    // MIB_IF_ROW2 (netioapi.h). Keep fixed-size buffers inline and blittable.
    [InlineArray(257)] private struct InterfaceString { private ushort _first; }
    [InlineArray(32)] private struct PhysicalAddress { private byte _first; }
    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceRow
    {
        internal ulong Luid;
        internal uint Index;
        internal Guid InterfaceGuid;
        internal InterfaceString Alias, Description;
        internal uint AddressLength;
        internal PhysicalAddress Current, Permanent;
        internal uint Mtu, Type, TunnelType, MediaType, PhysicalMedium, Access, Direction;
        internal byte Flags;
        internal OperationalStatus Status;
        internal uint AdminStatus, MediaConnectState;
        internal Guid NetworkGuid;
        internal uint ConnectionType;
        internal ulong TransmitSpeed, ReceiveSpeed;
        internal ulong InOctets, InUnicast, InOther, InDiscards, InErrors, Unknown, InUnicastBytes, InMulticastBytes, InBroadcastBytes;
        internal ulong OutOctets, OutUnicast, OutOther, OutDiscards, OutErrors, OutUnicastBytes, OutMulticastBytes, OutBroadcastBytes, QueueLength;
    }
}
