using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MiPlay.Windows.Browser;

internal sealed record BrowserNetwork(string Name, IPAddress Address, int PrefixLength)
{
    public string Label => $"{Name} ({Address})";

    public static IReadOnlyList<BrowserNetwork> Find()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses
                .Where(address => IsPrivateIpv4(address.Address) && address.PrefixLength is > 0 and < 32)
                .Select(address => new BrowserNetwork(adapter.Name, address.Address, address.PrefixLength)))
            .DistinctBy(network => network.Address)
            .ToArray();
    }

    public bool Contains(IPAddress? other)
    {
        if (other is null || other.AddressFamily != AddressFamily.InterNetwork) return false;
        if (IPAddress.IsLoopback(Address)) return IPAddress.IsLoopback(other);
        if (!IsPrivateIpv4(other)) return false;
        var offset = 32 - PrefixLength;
        return (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes()) >> offset) ==
            (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(other.GetAddressBytes()) >> offset);
    }

    private static bool IsPrivateIpv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
            (bytes[0] == 192 && bytes[1] == 168);
    }
}
