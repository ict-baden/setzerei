// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Plakette.Core.Devices;
using Plakette.Core.Platform;
using Plakette.Core.Printing;
using Setzerei.Core;
using Setzerei.Core.Computers;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using TransportException = Setzerei.Core.Printing.TransportException;

namespace Setzerei.Agent;

/// <summary>
/// Drucker dieses Computers und die Freigaben seines Verwalters. Jedes Ziel, das der Server nennt, geht hier durch; Namen werden hier
/// aufgelöst, und angesprochen wird genau die geprüfte Adresse.
/// </summary>
internal sealed partial class LocalPrinters(AgentFiles files, Func<IPrinterProvider>? provider = null)
{
    private static readonly StringComparison NameComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly TimeSpan DetailsAge = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ResolveTime = TimeSpan.FromSeconds(5);

    private readonly Func<IPrinterProvider> _provider = provider ?? (() => AgentPlatform.Printers);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (AgentQueue Queue, long At)> _details = new(StringComparer.Ordinal);
    private AgentPolicy? _policy;
    private string _stamp = "";

    /// <summary>Freigaben, wie sie gerade in der Datei stehen. Eine unlesbare Datei gibt nichts frei.</summary>
    public AgentPolicy Policy()
    {
        lock (_gate)
        {
            var stamp = files.Stamp(AgentFiles.PolicyFile);
            if (_policy is not null && stamp == _stamp) return _policy;
            _policy = files.Policy();
            _stamp = stamp;
            return _policy;
        }
    }

    /// <summary>Warteschlangen des Systems mit der Entscheidung, ob der Server sie benutzen darf.</summary>
    public IReadOnlyList<(AgentQueue Queue, bool Allowed)> List(out string? problem)
    {
        var queues = _provider();
        problem = queues.IsSupported ? null : queues.UnsupportedReason;
        if (!queues.IsSupported) return [];
        var list = queues.List();
        if (list.Count == 0) problem = queues.UnsupportedReason;
        var policy = Policy();
        return [.. list.OrderBy(q => q.Name, StringComparer.OrdinalIgnoreCase).Select(q => Details(queues, q)).Select(q => (q, Allows(policy, q)))];
    }

    /// <summary>Was der Server über diesen Computer erfährt.</summary>
    public AgentInventory Inventory()
    {
        var all = List(out var problem);
        var policy = Policy();
        return new AgentInventory { Problem = problem, Queues = [.. all.Where(q => q.Allowed).Select(q => q.Queue)], Hidden = all.Count(q => !q.Allowed), Networks = policy.Networks, Ports = policy.Networks.Count == 0 ? [] : policy.Ports };
    }

    /// <summary>Prüft ein Ziel und liefert es mit aufgelöster Adresse. Was nicht freigegeben ist, wirft <see cref="TransportException"/>.</summary>
    public async Task<PrinterTarget> CheckAsync(AgentTarget? wanted, CancellationToken ct)
    {
        if (wanted?.ToTarget() is not { } target) throw Failure(PrintingErrors.AgentTooOld.Info());
        if (PrinterAddress.AtComputer(target.Connection, target.Address, "") is not { } address) throw Failure(PrintingErrors.AddressInvalid.Info(("address", target.Address)));
        if (target.Connection == PrinterConnection.System)
        {
            var queue = (await Task.Run(() => List(out _), ct)).Where(q => string.Equals(q.Queue.Name, target.Address, NameComparison)).ToList();
            // Fehlt sie, meldet es der Weg selbst; verboten ist nur, was es gibt und nicht freigegeben ist.
            if (queue.Count == 0) throw Failure(PrintingErrors.SystemQueue.Info(("queue", target.Address), ("message", "")));
            return queue[0].Allowed ? target with { Address = queue[0].Queue.Name } : throw NotAllowed(target.Address);
        }
        var policy = Policy();
        if (policy.Networks.Count == 0 || !policy.Ports.Contains(address.Port)) throw NotAllowed(address.Text);
        var allowed = (await ResolveAsync(address.Host!, ct)).FirstOrDefault(ip => Networks.Allows(policy.Networks, ip.ToString())) ?? throw NotAllowed(address.Text);
        var endpoint = new IPEndPoint(allowed, address.Port).ToString();
        return target with { Address = address.Queue is null ? endpoint : $"{endpoint}/{address.Queue}" };
    }

    /// <summary>Ein Netz lässt sich durchsuchen, wenn es ganz freigegeben ist, ebenso alle Ports.</summary>
    public (IPNetwork Network, IReadOnlyList<int> Ports) CheckSearch(AgentSearch? search)
    {
        var policy = Policy();
        if (search is null || !NetworkSearch.IsSearchable(search.Network) || !Networks.TryParse(search.Network, out var network)) throw Failure(PrintingErrors.AgentTooOld.Info());
        if (!NetworkSearch.IsWithin(network, policy.Networks) || search.Ports is not { Count: > 0 } ports || !ports.All(policy.Ports.Contains)) throw NotAllowed(search.Network);
        return (network, [.. ports.Distinct()]);
    }

    /// <summary>
    /// Freigegeben ist, was ein Muster nennt und keine Ausnahme trifft. Ziele ohne Gerät (Datei, Fax, Notizblätter, Drucker einer
    /// Fernsitzung) brauchen den genauen Namen: Sie fragen sonst am Bildschirm nach oder schreiben Dateien.
    /// </summary>
    internal static bool Allows(AgentPolicy policy, AgentQueue queue)
    {
        if (policy.Blocked.Any(p => Matches(p, queue.Name))) return false;
        if (policy.Printers.Any(p => string.Equals(p, queue.Name, StringComparison.OrdinalIgnoreCase))) return true;
        return !IsVirtual(queue) && policy.Printers.Any(p => Matches(p, queue.Name));
    }

    /// <summary>Hinter dieser Warteschlange steht kein Gerät.</summary>
    internal static bool IsVirtual(AgentQueue queue)
    {
        var port = queue.Port ?? "";
        return VirtualPorts.Any(p => port.StartsWith(p, StringComparison.OrdinalIgnoreCase)) || SessionPort().IsMatch(port);
    }

    /// <summary>Muster mit <c>*</c>, ohne Beachtung der Schreibweise.</summary>
    internal static bool Matches(string pattern, string name) =>
        Regex.IsMatch(name, "^" + Regex.Escape(pattern.Trim()).Replace("\\*", ".*", StringComparison.Ordinal) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking);

    private static readonly string[] VirtualPorts = ["PORTPROMPT:", "SHRFAX:", "XPSPORT:", "FILE:", "NUL", "MICROSOFT.OFFICE.ONENOTE", "ONENOTE", "CUPS-PDF:", "FILE:/"];

    /// <summary>Umgeleiteter Drucker einer Fernsitzung unter Windows.</summary>
    [GeneratedRegex(@"^TS\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SessionPort();

    /// <summary>Treiberangaben ändern sich selten und kosten je Warteschlange einen Aufruf.</summary>
    private AgentQueue Details(IPrinterProvider queues, SystemPrinter printer)
    {
        var now = Environment.TickCount64;
        lock (_gate)
        {
            if (_details.TryGetValue(printer.Name, out var known) && now - known.At < DetailsAge.TotalMilliseconds) return known.Queue with { IsDefault = printer.IsDefault };
        }
        var info = queues is IPrinterDriverSettings driver ? driver.DriverInfo(printer.Name) : null;
        var queue = new AgentQueue
        {
            Name = printer.Name, IsDefault = printer.IsDefault, Driver = info?.DriverName, DriverVersion = DriverVersion(info), Port = Harmless(info?.Port), Model = info?.Model == info?.DriverName ? null : info?.Model,
        };
        lock (_gate) _details[printer.Name] = (queue, now);
        return queue;
    }

    /// <summary>Anschluss ohne Zugangsdaten: CUPS-Adressen dürfen Name und Kennwort enthalten.</summary>
    internal static string? Harmless(string? port)
    {
        if (port is null || port.IndexOf("://", StringComparison.Ordinal) is var scheme && scheme < 0) return port;
        var rest = port[(scheme + 3)..];
        var end = rest.IndexOf('/') is >= 0 and var slash ? slash : rest.Length;
        return rest[..end].LastIndexOf('@') is >= 0 and var at ? port[..(scheme + 3)] + rest[(at + 1)..] : port;
    }

    /// <summary>
    /// Fassung des Treibers: unter Windows die, die der Hersteller beim Einrichten angegeben hat, sonst die der Treiberdatei. CUPS kennt keine.
    /// </summary>
    private static string? DriverVersion(PrinterDriverInfo? info)
    {
        if (!OperatingSystem.IsWindows() || info?.DriverName is not { Length: > 0 } driver) return null;
        try
        {
            foreach (var environment in (string[])["Windows x64", "Windows ARM64", "Windows NT x86"])
            {
                foreach (var generation in (string[])["Version-4", "Version-3"])
                {
                    using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Print\Environments\{environment}\Drivers\{generation}\{driver}");
                    if (key?.GetValue("DriverVersion") is string { Length: > 0 } version && version != "0.0.0.0") return version;
                }
            }
            return info.DriverPath is { } path && File.Exists(path) && FileVersionInfo.GetVersionInfo(path) is { FileMajorPart: var major } file && (major > 0 || file.FileMinorPart > 0)
                ? string.Create(CultureInfo.InvariantCulture, $"{major}.{file.FileMinorPart}.{file.FileBuildPart}.{file.FilePrivatePart}")
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var ip)) return [ip];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ResolveTime);
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, limit.Token);
            return addresses.Length > 0 ? addresses : throw Failure(PrintingErrors.HostNotFound.Info(("host", host)));
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw Failure(PrintingErrors.HostNotFound.Info(("host", host)));
        }
    }

    private static TransportException NotAllowed(string address) => Failure(PrintingErrors.TargetNotAllowed.Info(("address", address)));

    private static TransportException Failure(ErrorInfo error) => new(error, started: false);
}
