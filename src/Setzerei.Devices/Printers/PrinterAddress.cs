// SPDX-License-Identifier: MIT
using System.Globalization;
using Plakette.Core.Devices;
using Plakette.Core.Printing;

namespace Setzerei.Core.Printers;

/// <summary>Adresse eines Druckers in einheitlicher Schreibweise.</summary>
/// <param name="Text">Anzeige: <c>host[:port]</c>, <c>host[:port]/warteschlange</c>, Name der Warteschlange oder Datei.</param>
/// <param name="Key">Schlüssel zum Vergleichen; zwei Drucker mit demselben Schlüssel sind dasselbe Gerät.</param>
/// <param name="Host">Rechner bei Netzwerkdruckern.</param>
/// <param name="Port">Port bei Netzwerkdruckern.</param>
/// <param name="Queue">Name der Warteschlange bei LPR und Systemdruckern.</param>
internal sealed partial record PrinterAddress(string Text, string Key, string? Host = null, int Port = 0, string? Queue = null)
{
    /// <summary>Port von LPR.</summary>
    public const int LprPort = 515;

    private const int MaxLength = 300;

    /// <summary>
    /// Liest eine Adresse an einem Computer mit Agent. Der Schlüssel gilt nur dort: Dieselbe Adresse meint in einem anderen Netz ein anderes
    /// Gerät. Namen von Warteschlangen folgen Windows, mit Leerzeichen und als Freigabe <c>\\rechner\drucker</c>.
    /// </summary>
    public static PrinterAddress? AtComputer(PrinterConnection connection, string? text, string computerId)
    {
        if (connection == PrinterConnection.File) return null;
        var name = text?.Trim() ?? "";
        var address = connection != PrinterConnection.System ? Parse(connection, text)
            : name.Length is 0 or > 220 || name.Any(char.IsControl) || name.Contains(',') || name.Contains('"') ? null : new PrinterAddress(name, $"system:{name.ToLowerInvariant()}", Queue: name);
        return address is null ? null : address with { Key = $"{computerId}/{address.Key}" };
    }

    /// <summary>Liest eine Adresse; <c>null</c>, wenn sie für diesen Weg nicht taugt.</summary>
    public static PrinterAddress? Parse(PrinterConnection connection, string? text)
    {
        text = text?.Trim() ?? "";
        if (text.Length is 0 or > MaxLength || text.Any(char.IsControl)) return null;
        return connection switch
        {
            PrinterConnection.Network => Tcp(NetworkTransport.ParseAddress(text), NetworkTransport.DefaultPort),
            PrinterConnection.Tls => Tcp(TlsTransport.ParseAddress(text), TlsTransport.DefaultPort),
            PrinterConnection.Lpr => Lpr(text),
            PrinterConnection.System => QueuePattern().IsMatch(text) ? new PrinterAddress(text, $"system:{text}", Queue: text) : null,
            PrinterConnection.File => FilePattern().IsMatch(text) ? new PrinterAddress(text, $"file:{text.ToLowerInvariant()}") : null,
            _ => null,
        };
    }

    private static PrinterAddress? Tcp((string Host, int Port)? target, int defaultPort) => target is { } t
        ? new PrinterAddress(Endpoint(t.Host, t.Port, defaultPort), $"tcp:{t.Host.ToLowerInvariant()}|{t.Port.ToString(CultureInfo.InvariantCulture)}", t.Host, t.Port)
        : null;

    private static PrinterAddress? Lpr(string text)
    {
        var slash = text.IndexOf('/');
        if (slash < 1) return null;
        var queue = text[(slash + 1)..].Trim();
        var server = text[..slash].Trim();
        if (!QueuePattern().IsMatch(queue) || NetworkTransport.ParseAddress(server) is not { } target) return null;
        var port = HasPort(server) ? target.Port : LprPort;
        return new PrinterAddress($"{Endpoint(target.Host, port, LprPort)}/{queue}", $"lpr:{target.Host.ToLowerInvariant()}|{port.ToString(CultureInfo.InvariantCulture)}/{queue}", target.Host, port, queue);
    }

    private static bool HasPort(string server) => server.StartsWith('[') ? server.Contains("]:", StringComparison.Ordinal) : server.Count(c => c == ':') == 1;

    private static string Endpoint(string host, int port, int defaultPort)
    {
        var name = host.Contains(':') ? $"[{host}]" : host;
        return port == defaultPort ? name : $"{name}:{port.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>Name einer Warteschlange: keine Leerzeichen, Schrägstriche und Rauten, nicht mit Minus beginnend (gälte als Schalter).</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^[^\s/#\-\\""'][^\s/#\\""']{0,126}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex QueuePattern();

    /// <summary>Dateiname ohne Pfad; die Datei liegt immer im Datenordner.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^[\p{L}\p{Nd}_][\p{L}\p{Nd}_\- ]{0,100}(\.[A-Za-z0-9]{1,10})?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex FilePattern();
}
