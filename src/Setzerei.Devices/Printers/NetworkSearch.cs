// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Plakette.Core.Devices.Discovery;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printers;

/// <summary>
/// Sucht Drucker in einem Netz, das ein Verwalter erlaubt hat. Gedruckt wird dabei nie. Rundrufe (mDNS) gibt es nicht, weil sie sich nicht auf
/// eingetragene Netze beschränken lassen.
/// </summary>
internal static class NetworkSearch
{
    /// <summary>Größtes Netz: 4096 Adressen.</summary>
    public const int MinPrefix = 20;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>Ist ein IPv4-Netz, das sich ganz durchsuchen lässt.</summary>
    public static bool IsSearchable(string? text) => Networks.TryParse(text, out var network) && network.BaseAddress.AddressFamily == AddressFamily.InterNetwork && network.PrefixLength >= MinPrefix;

    /// <summary>Das Netz liegt ganz in einem der erlaubten.</summary>
    public static bool IsWithin(IPNetwork network, IEnumerable<string> allowed) =>
        allowed.Any(a => Networks.TryParse(a, out var outer) && outer.BaseAddress.AddressFamily == network.BaseAddress.AddressFamily && outer.PrefixLength <= network.PrefixLength && outer.Contains(network.BaseAddress));

    /// <summary>Adressen eines IPv4-Netzes, ab /30 ohne Netz- und Rundrufadresse.</summary>
    public static IReadOnlyList<IPAddress> AddressesOf(IPNetwork network)
    {
        var first = BinaryPrimitives.ReadUInt32BigEndian(network.BaseAddress.GetAddressBytes());
        var count = 1u << (32 - network.PrefixLength);
        var (from, to) = count > 2 ? (first + 1, first + count - 2) : (first, first + count - 1);
        var list = new List<IPAddress>();
        for (long value = from; value <= to; value++)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)value);
            list.Add(new IPAddress(bytes));
        }
        return list;
    }

    /// <summary>Durchsucht das Netz an jedem der Ports.</summary>
    public static async Task<IReadOnlyList<DiscoveredPrinter>> RunAsync(IPNetwork network, IReadOnlyList<int> ports, bool useSnmp, string snmpCommunity, CancellationToken ct)
    {
        var found = new List<DiscoveredPrinter>();
        foreach (var port in ports)
        {
            found.AddRange(await PrinterDiscovery.DiscoverAsync(new DiscoveryOptions
            {
                Port = port, Addresses = AddressesOf(network), ConnectTimeout = ConnectTimeout, UseMdns = false, UseSnmp = useSnmp, SnmpCommunity = snmpCommunity, QueryZpl = true, QueryZplAll = false,
            }, null, ct));
        }
        return found;
    }
}
