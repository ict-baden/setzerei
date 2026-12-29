// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Devices;
using Plakette.Core.Devices.Discovery;
using Plakette.Core.Model;
using Plakette.Core.Platform;
using Plakette.Core.Printing;
using Setzerei.Core.Audit;
using Setzerei.Core.Computers;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Printers;

/// <summary>Was durchsucht werden darf.</summary>
/// <param name="Networks">Vom Verwalter eingetragene Netze.</param>
/// <param name="Ports">Ports, die geprüft werden.</param>
/// <param name="SystemQueues">Warteschlangen des Betriebssystems, falls es welche gibt.</param>
/// <param name="Computers">Computer, von denen aus der Anfragende suchen darf; bei einer Anfrage zu einem Computer leer.</param>
/// <param name="Suggested">Netze, in denen der Server selbst steht und die noch nicht eingetragen sind; nur für den, der sie eintragen darf. Durchsucht werden sie nicht.</param>
public sealed record DiscoveryScope(
    IReadOnlyList<DiscoveryNetwork> Networks, IReadOnlyList<int> Ports, IReadOnlyList<string> SystemQueues, IReadOnlyList<DiscoveryComputer> Computers, IReadOnlyList<DiscoveryNetwork> Suggested);

/// <summary>Computer, dessen Agent in seinem Netz suchen kann.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name.</param>
/// <param name="Connected">Ist gerade verbunden.</param>
/// <param name="Networks">Zahl der Netze, die am Computer freigegeben sind.</param>
public sealed record DiscoveryComputer(string Id, string Name, bool Connected, int Networks);

/// <summary>Durchsuchbares Netz.</summary>
/// <param name="Network">Netz als <c>adresse/länge</c>.</param>
/// <param name="Addresses">Zahl der Adressen.</param>
public sealed record DiscoveryNetwork(string Network, int Addresses);

/// <summary>Auftrag zur Suche.</summary>
public sealed record DiscoveryRequest
{
    /// <summary>Netz oder einzelne Adresse innerhalb der eingetragenen Netze.</summary>
    public string? Network { get; init; }

    /// <summary>Computer, dessen Agent sucht; <c>null</c> = der Server selbst.</summary>
    public string? ComputerId { get; init; }
}

/// <summary>Vorschlag zu Sprache und Gerätefamilie eines gefundenen Druckers.</summary>
/// <param name="Language">Druckersprache.</param>
/// <param name="DeviceProfile">Gerätefamilie.</param>
/// <param name="Confidence"><c>high</c>, <c>medium</c> oder <c>low</c>.</param>
public sealed record DiscoverySuggestion(PrinterLanguage Language, string? DeviceProfile, string Confidence);

/// <summary>Gefundener Drucker.</summary>
public sealed record DiscoveredDevice
{
    /// <summary>Adresse zum Eintragen.</summary>
    public required string Address { get; init; }

    /// <summary>Name laut Gerät.</summary>
    public string? Name { get; init; }

    /// <summary>Hersteller.</summary>
    public string? Manufacturer { get; init; }

    /// <summary>Modell oder Beschreibung.</summary>
    public string? Model { get; init; }

    /// <summary>Vorschlag; <c>null</c>, wenn das Gerät nichts über sich verrät.</summary>
    public DiscoverySuggestion? Suggestion { get; init; }

    /// <summary>Schon eingerichteter Drucker mit dieser Adresse; der Name nur, wenn der Anfragende ihn sehen darf.</summary>
    public NamedRef? Existing { get; init; }

    /// <summary>Ist schon eingerichtet.</summary>
    public bool Known { get; init; }
}

/// <summary>Verbindung vor dem Einrichten prüfen.</summary>
public sealed record PrinterTest
{
    /// <summary>Computer, dessen Agent den Drucker anspricht; <c>null</c> = der Server selbst.</summary>
    public string? ComputerId { get; init; }

    /// <summary>Weg zum Gerät.</summary>
    public PrinterConnection? Connection { get; init; }

    /// <summary>Adresse.</summary>
    public string? Address { get; init; }

    /// <summary>Erwarteter Fingerabdruck bei TLS; ohne ihn liefert die Prüfung den des Geräts.</summary>
    public string? CertificateSha256 { get; init; }

    /// <summary>Druckersprache; bestimmt, wie nach dem Zustand gefragt wird.</summary>
    public PrinterLanguage? Language { get; init; }

    /// <summary>Gerätefamilie.</summary>
    public string? DeviceProfile { get; init; }
}

/// <summary>Ergebnis der Prüfung.</summary>
public sealed record PrinterTestResult
{
    /// <summary>Das Gerät oder die Warteschlange antwortet.</summary>
    public required bool Reachable { get; init; }

    /// <summary>Zustand.</summary>
    public required PrinterHealth Health { get; init; }

    /// <summary>Gründe als Textschlüssel.</summary>
    public required IReadOnlyList<string> Reasons { get; init; }

    /// <summary>Technische Einzelheiten.</summary>
    public string? Detail { get; init; }

    /// <summary>Fingerabdruck des Geräts bei TLS.</summary>
    public string? CertificateSha256 { get; init; }

    /// <summary>Dauer in Millisekunden.</summary>
    public required int Milliseconds { get; init; }
}

/// <summary>
/// Sucht Drucker in Netzen, die ein Verwalter eingetragen hat, und prüft Verbindungen vor dem Einrichten, vom Server aus oder über den Agenten
/// eines Computers. Dort gelten die Netze, die der Verwalter des Computers erlaubt.
/// </summary>
internal sealed class PrinterDiscoveryService(Db db, ISettings settings, PrinterStatusService status, PrinterProbe probe, IAuditLog audit, Clock clock, IServiceProvider services)
{
    private readonly ConcurrentDictionary<string, bool> _running = new(StringComparer.Ordinal);
    private readonly Lazy<IComputerAccess> _computers = new(services.GetRequiredService<IComputerAccess>); // Modul computers, erst beim Gebrauch auflösen

    public static bool IsPort(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535;

    public async Task<DiscoveryScope> ScopeAsync(IAccess access, string? computerId = null, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersDiscover);
        if (computerId is not null)
        {
            var (computer, names) = await db.ReadAsync(async r =>
            {
                var row = await ComputerAsync(r, access, computerId);
                return (row, await r.QueryAsync<string>("SELECT name FROM computer_queues WHERE computer_id = @Id ORDER BY name_key", new { row.Id }));
            }, ct);
            return new DiscoveryScope(NetworksOf(SetzereiJson.ReadList(computer.Networks)), computer.PortList, names, [], []);
        }
        var discovery = await settings.GetAsync<PrinterDiscoverySettings>(ct);
        var queues = await Task.Run(() => PlakettePlatform.Current.Printers is { IsSupported: true } system ? system.List().Select(p => p.Name).Order(StringComparer.OrdinalIgnoreCase).ToList() : [], ct);
        var (condition, groups) = access.PrinterGroups(PrinterRight.Manage).Sql("c.group_id", "groups");
        var computers = await db.ReadAsync(r => r.QueryAsync<ComputerRow>($"SELECT c.* FROM computers c WHERE c.key_hash IS NOT NULL AND c.blocked = 0 AND {condition} ORDER BY c.name_key", new { groups }), ct);
        return new DiscoveryScope(NetworksOf(discovery.Networks), PortsOf(discovery), queues,
            [.. computers.Select(c => new DiscoveryComputer(c.Id, c.Name, c.StateAt(clock.UnixMs) == ComputerState.Connected, SetzereiJson.ReadList(c.Networks).Count(NetworkSearch.IsSearchable)))],
            access.Has(Permissions.PrintersManage) ? NetworksOf(await Task.Run(() => OwnNetworks(discovery.Networks), ct)) : []);
    }

    public async Task<IReadOnlyList<DiscoveredDevice>> DiscoverAsync(IAccess access, DiscoveryRequest request, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersDiscover);
        var validation = new Validation();
        if (string.IsNullOrWhiteSpace(request.Network)) validation.Add("network", "common.required");
        else if (!NetworkSearch.IsSearchable(request.Network)) validation.Add("network", "printers.networkInvalid");
        validation.ThrowIfInvalid();
        var computer = string.IsNullOrEmpty(request.ComputerId) ? null : await db.ReadAsync(r => ComputerAsync(r, access, request.ComputerId), ct);
        var discovery = await settings.GetAsync<PrinterDiscoverySettings>(ct);
        var network = Parse(request.Network!);
        if (!NetworkSearch.IsWithin(network, (computer is null ? discovery.Networks : SetzereiJson.ReadList(computer.Networks)).Where(NetworkSearch.IsSearchable)))
            throw PrinterErrors.NetworkNotAllowed.ForField("network", null, ("network", network.ToString()));
        // Je Netz eine Suche zur Zeit: Viele gleichzeitige Verbindungen sähen dort wie ein Angriff aus.
        var place = computer?.Id ?? "";
        if (!_running.TryAdd(place, true)) throw PrinterErrors.DiscoveryRunning.Error();
        try
        {
            var ports = PortsOf(discovery);
            if (computer is not null) ports = [.. ports.Intersect(computer.PortList).DefaultIfEmpty(computer.PortList.FirstOrDefault(NetworkTransport.DefaultPort))];
            await audit.WriteAsync(access.Actor, new AuditEntry("printers", "discovery.started")
            {
                Target = computer is null ? null : ComputerService.TargetOf(computer), Details = new { network = network.ToString(), ports = string.Join(", ", ports) },
            }, ct);
            if (computer is null) return await DescribeAsync(access, [.. (await NetworkSearch.RunAsync(network, ports, discovery.UseSnmp, discovery.SnmpCommunity, ct)).Select(AgentFound.Of)], null, ct);
            var found = await _computers.Value.DiscoverAsync(computer.Id, new AgentSearch(network.ToString(), ports, discovery.UseSnmp, discovery.SnmpCommunity), ct);
            return await DescribeAsync(access, [.. found.Take(5000)], computer.Id, ct);
        }
        finally
        {
            _running.TryRemove(place, out _);
        }
    }

    public async Task<PrinterTestResult> TestAsync(IAccess access, PrinterTest input, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintersManage);
        var computer = string.IsNullOrEmpty(input.ComputerId) ? null : await db.ReadAsync(r => ComputerAsync(r, access, input.ComputerId), ct);
        var validation = new Validation();
        var way = input.Connection ?? PrinterConnection.Network;
        var language = input.Language ?? PrinterLanguage.Zpl;
        if (way == PrinterConnection.Group || !Enum.IsDefined(way)) validation.Add("connection", "common.unknownValue");
        if (!PrinterCatalog.IsKnown(language)) validation.Add("language", "common.unknownValue");
        var address = computer is null ? PrinterAddress.Parse(way, input.Address) : PrinterAddress.AtComputer(way, input.Address, computer.Id);
        if (address is null) validation.Add("address", string.IsNullOrWhiteSpace(input.Address) ? "common.required" : "printers.addressInvalid");
        var certificate = TlsTransport.NormalizeFingerprint(input.CertificateSha256);
        if (!string.IsNullOrWhiteSpace(input.CertificateSha256) && certificate is null) validation.Add("certificateSha256", "printers.certificateInvalid");
        validation.ThrowIfInvalid();

        var timeout = TimeSpan.FromSeconds((await settings.GetAsync<PrinterMonitoringSettings>(ct)).TimeoutSeconds);
        // Ist das Gerät schon eingerichtet, gehört die einzige Verbindung vielleicht gerade einem Druckauftrag.
        var existing = await db.ReadAsync(r => r.ScalarAsync<string>("SELECT id FROM printers WHERE address_key = @Key", new { address!.Key }), ct);
        return existing is null ? await RunAsync(ct) : await status.ConnectedAsync(existing, RunAsync, ct);

        async Task<PrinterTestResult> RunAsync(CancellationToken limit)
        {
            var started = Stopwatch.GetTimestamp();
            var target = new PrinterTarget(existing ?? "test", way, address!.Text, way == PrinterConnection.Tls ? certificate : null, computer?.Id, language, PrinterCatalog.Profile(input.DeviceProfile, language)?.Id);
            var look = way == PrinterConnection.Tls && certificate is null;
            ProbeResult result;
            if (computer is not null) result = look ? await _computers.Value.CertificateAsync(target, timeout, limit) : await _computers.Value.ProbeAsync(target, timeout, limit);
            else if (look)
            {
                var (seen, failure) = await probe.CertificateAsync(address.Text, timeout, limit);
                result = failure ?? new ProbeResult(PrinterHealth.Unknown, []) { Certificate = seen };
            }
            else result = await probe.RunAsync(target, timeout, limit);
            return new PrinterTestResult
            {
                Reachable = result.Reachable, Health = result.Health, Reasons = result.Reasons, Detail = result.Detail, CertificateSha256 = result.Certificate,
                Milliseconds = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            };
        }
    }

    /// <summary>Private IPv4-Netze, in denen dieser Rechner steht, höchstens fünf; aus einem großen nur der Teil um die eigene Adresse.</summary>
    private static IReadOnlyList<string> OwnNetworks(IReadOnlyList<string> entered)
    {
        try
        {
            return
            [
                .. NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses).Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => Around(a.Address, a.PrefixLength)).OfType<IPNetwork>().Distinct()
                    .Where(n => !NetworkSearch.IsWithin(n, entered.Where(NetworkSearch.IsSearchable))).Select(n => n.ToString()).Take(5),
            ];
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException) { return []; } // nur ein Vorschlag
    }

    /// <summary>Das Netz um diese Adresse, höchstens 256 Adressen groß; <c>null</c>, wenn sie nicht zu einem privaten Netz gehört.</summary>
    internal static IPNetwork? Around(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4 || !(bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and < 32) || (bytes[0] == 192 && bytes[1] == 168)) || prefix is < 8 or > 30) return null;
        var length = Math.Max(prefix, 24);
        BinaryPrimitives.WriteUInt32BigEndian(bytes, BinaryPrimitives.ReadUInt32BigEndian(bytes) & (uint.MaxValue << (32 - length)));
        return new IPNetwork(new IPAddress(bytes), length);
    }

    /// <summary>Wer von einem Computer aus Geräte anspricht, muss dessen Gruppe verwalten.</summary>
    private static async Task<ComputerRow> ComputerAsync(DbSession session, IAccess access, string id)
    {
        var computer = await ComputerService.FindVisibleAsync(session, access, id);
        access.RequirePrinterGroup(computer.GroupId, PrinterRight.Manage);
        return computer;
    }

    private static IPNetwork Parse(string text) => Networks.TryParse(text, out var network) ? network : throw new FormatException(text);

    private static IReadOnlyList<DiscoveryNetwork> NetworksOf(IEnumerable<string> networks) =>
        [.. networks.Where(NetworkSearch.IsSearchable).Select(Parse).Select(n => new DiscoveryNetwork(n.ToString(), NetworkSearch.AddressesOf(n).Count))];

    private static IReadOnlyList<int> PortsOf(PrinterDiscoverySettings discovery) => [.. discovery.Ports.Where(IsPort).Select(p => int.Parse(p, CultureInfo.InvariantCulture)).Distinct()];

    private async Task<IReadOnlyList<DiscoveredDevice>> DescribeAsync(IAccess access, IReadOnlyList<AgentFound> found, string? computerId, CancellationToken ct)
    {
        var addresses = found.Select(p => (Printer: p, Address: computerId is null ? PrinterAddress.Parse(PrinterConnection.Network, p.Address) : PrinterAddress.AtComputer(PrinterConnection.Network, p.Address, computerId)))
            .Where(p => p.Address is not null).DistinctBy(p => p.Address!.Key).ToList();
        var known = (await db.ReadAsync(r => r.QueryAsync<PrinterRow>("SELECT * FROM printers WHERE address_key {IN keys}", new { keys = JsonList.Of(addresses.Select(a => a.Address!.Key)) }), ct))
            .ToDictionary(p => p.AddressKey!, StringComparer.Ordinal);
        return
        [
            .. addresses.Select(a =>
            {
                var printer = known.GetValueOrDefault(a.Address!.Key);
                return new DiscoveredDevice
                {
                    Address = a.Address.Text, Name = Clean(a.Printer.Name), Manufacturer = Clean(a.Printer.Manufacturer), Model = Clean(a.Printer.Model), Suggestion = Suggestion(a.Printer),
                    Known = printer is not null, Existing = printer is not null && access.HasPrinterGroup(printer.GroupId, PrinterRight.See) ? new NamedRef(printer.Id, printer.Name) : null,
                };
            }),
        ];

        // Text vom Gerät: Er landet in Feldern mit höchstens 100 Zeichen.
        static string? Clean(string? text)
        {
            var clean = new string([.. (text ?? "").Select(c => char.IsControl(c) ? ' ' : c)]).Trim();
            return clean.Length == 0 ? null : clean.Length <= 100 ? clean : clean[..100].TrimEnd();
        }
    }

    private static DiscoverySuggestion? Suggestion(AgentFound found) =>
        EnumText.TryParse<PrinterLanguage>(found.Language, out var language) && PrinterCatalog.IsKnown(language) && found.Confidence is "high" or "medium" or "low"
            ? new DiscoverySuggestion(language, PrinterCatalog.Profile(found.ProfileId, language)?.Id, found.Confidence!)
            : null;
}
