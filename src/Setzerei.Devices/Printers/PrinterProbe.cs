// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Plakette.Core.Devices;
using Plakette.Core.Platform;
using Plakette.Core.Printing;
using Plakette.Core.Printing.Jobs;

namespace Setzerei.Core.Printers;

/// <summary>Ergebnis einer Abfrage.</summary>
internal sealed record ProbeResult(PrinterHealth Health, IReadOnlyList<string> Reasons, string? Detail = null)
{
    /// <summary>Fingerabdruck, den das Gerät gezeigt hat (nur TLS).</summary>
    public string? Certificate { get; init; }

    /// <summary>Das Gerät oder die Warteschlange ist da.</summary>
    public bool Reachable => Health != PrinterHealth.Offline;
}

/// <summary>
/// Fragt einen Drucker nach seinem Zustand, ohne etwas zu drucken. Geräte ohne Statusprotokoll bekommen nichts gesendet; bei ihnen steht nur
/// fest, ob sie eine Verbindung annehmen.
/// </summary>
internal sealed class PrinterProbe(Func<IPrinterProvider>? provider = null)
{
    private const int MaxDetail = 500;
    private readonly Func<IPrinterProvider> _provider = provider ?? (() => PlakettePlatform.Current.Printers);

    public Task<ProbeResult> RunAsync(PrinterTarget target, TimeSpan timeout, CancellationToken ct) => RunAsync(target.Connection, target.Definition, target.Address, timeout, ct);

    public async Task<ProbeResult> RunAsync(PrinterConnection connection, PrinterDefinition definition, string address, TimeSpan timeout, CancellationToken ct)
    {
        switch (connection)
        {
            case PrinterConnection.Network:
            case PrinterConnection.Tls:
                return await NetworkAsync(connection, definition, address, timeout, ct);
            case PrinterConnection.Lpr:
                var target = PrinterAddress.Parse(connection, address) ?? throw new InvalidOperationException($"Ungültige Adresse „{address}“.");
                return await ConnectAsync(target.Host!, target.Port, timeout, ct) ?? new ProbeResult(PrinterHealth.Unknown, [PrinterReasons.Reachable]);
            case PrinterConnection.System:
                return await Task.Run(() => SystemQueue(address), ct).WaitAsync(timeout + TimeSpan.FromSeconds(10), ct);
            default:
                return new ProbeResult(PrinterHealth.Ready, []); // Datei: nur für Tests und Demo, immer bereit
        }
    }

    /// <summary>Liest den Fingerabdruck eines Geräts, damit ein Mensch ihn vergleichen kann; <c>null</c>, wenn keine TLS-Verbindung zustande kommt.</summary>
    public async Task<(string? Certificate, ProbeResult? Failure)> CertificateAsync(string address, TimeSpan timeout, CancellationToken ct)
    {
        var target = PrinterAddress.Parse(PrinterConnection.Tls, address) ?? throw new InvalidOperationException($"Ungültige Adresse „{address}“.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(target.Host!, target.Port, limit.Token);
            string? seen = null;
            await using var ssl = new SslStream(client.GetStream(), false, (_, certificate, _, _) =>
            {
                seen = certificate is null ? null : TlsTransport.Fingerprint(certificate);
                return true; // nur ansehen; gesendet wird nichts
            });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = target.Host!, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, limit.Token);
            return (seen, seen is null ? Offline(PrinterReasons.TlsFailed) : null);
        }
        catch (Exception ex) when (Failure(ex, ct) is { } failure)
        {
            return (null, failure);
        }
    }

    private async Task<ProbeResult> NetworkAsync(PrinterConnection connection, PrinterDefinition definition, string address, TimeSpan timeout, CancellationToken ct)
    {
        var target = PrinterAddress.Parse(connection, address) ?? throw new InvalidOperationException($"Ungültige Adresse „{address}“.");
        if (connection == PrinterConnection.Tls)
        {
            var (seen, failure) = await CertificateAsync(address, timeout, ct);
            if (failure is not null) return failure;
            if (!string.Equals(seen, definition.CertificateSha256, StringComparison.OrdinalIgnoreCase)) return new ProbeResult(PrinterHealth.Error, [PrinterReasons.CertificateMismatch], seen) { Certificate = seen };
        }
        if (PrinterQuery.StatusRefusal(definition) is not null)
        {
            var closed = connection == PrinterConnection.Tls ? null : await ConnectAsync(target.Host!, target.Port, timeout, ct);
            return closed ?? new ProbeResult(PrinterHealth.Unknown, [PrinterReasons.Reachable]);
        }
        PrinterStatus status;
        try
        {
            status = await PrinterQuery.QueryStatusAsync(definition, timeout, ct);
        }
        catch (IOException ex)
        {
            if (connection != PrinterConnection.Tls) return Offline(PrinterReasons.NoAnswer, ex.Message);
            // Das Zertifikat stimmte eben noch: Das Gerät nimmt gerade keine zweite Verbindung an oder schweigt.
            return new ProbeResult(PrinterHealth.Unknown, [PrinterReasons.NoStatusAnswer], Shorten(ex.Message));
        }
        if (status.Answered)
        {
            var (health, reasons) = PrinterReasons.Of(status);
            return new ProbeResult(health, reasons, DetailOf(status));
        }
        if (status.Refused) return Offline(PrinterReasons.Refused);
        // Keine Antwort heißt nicht „aus“: Manche Geräte beantworten die Abfrage nicht, drucken aber.
        return await ConnectAsync(target.Host!, target.Port, timeout, ct) ?? new ProbeResult(PrinterHealth.Unknown, [PrinterReasons.NoStatusAnswer]);
    }

    /// <summary><c>null</c>, wenn das Gerät eine Verbindung annimmt.</summary>
    private static async Task<ProbeResult?> ConnectAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, limit.Token);
            return null;
        }
        catch (Exception ex) when (Failure(ex, ct) is { } failure)
        {
            Trace.TraceInformation($"Drucker {host}:{port} nicht erreichbar: {ex.Message}");
            return failure;
        }
    }

    private static ProbeResult? Failure(Exception exception, CancellationToken ct) => exception switch
    {
        OperationCanceledException when !ct.IsCancellationRequested => Offline(PrinterReasons.NoAnswer),
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => Offline(PrinterReasons.Refused),
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain or SocketError.NoRecovery } => Offline(PrinterReasons.HostUnknown),
        SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown or SocketError.HostDown } => Offline(PrinterReasons.Unreachable),
        SocketException ex => Offline(PrinterReasons.NoAnswer, ex.SocketErrorCode.ToString()),
        AuthenticationException ex => new ProbeResult(PrinterHealth.Error, [PrinterReasons.TlsFailed], Shorten(ex.InnerException?.Message ?? ex.Message)),
        IOException ex => new ProbeResult(PrinterHealth.Error, [PrinterReasons.TlsFailed], Shorten(ex.Message)),
        _ => null,
    };

    private ProbeResult SystemQueue(string name)
    {
        var printers = _provider();
        if (!printers.IsSupported) return new ProbeResult(PrinterHealth.Error, [PrinterReasons.SystemUnavailable], Shorten(printers.UnsupportedReason));
        return printers.List().Any(p => string.Equals(p.Name, name, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            ? new ProbeResult(PrinterHealth.Unknown, [PrinterReasons.Reachable])
            : new ProbeResult(PrinterHealth.Error, [PrinterReasons.QueueMissing], Shorten(printers.UnsupportedReason));
    }

    private static ProbeResult Offline(string reason, string? detail = null) => new(PrinterHealth.Offline, [reason], Shorten(detail));

    private static string? DetailOf(PrinterStatus status)
    {
        var parts = new List<string>();
        if (status.Raw is { } raw) parts.Add(PrinterStatus.Shortened(raw));
        if (status.ErrorCode is { } code) parts.Add($"error {code}");
        if (status.OtherErrors != 0) parts.Add($"errors {status.OtherErrors:X8}");
        if ((status.Warnings & ~0xFu) != 0) parts.Add($"warnings {status.Warnings:X8}");
        return parts.Count == 0 ? null : Shorten(string.Join(" · ", parts));
    }

    private static string? Shorten(string? text) => text is { Length: > MaxDetail } ? text[..MaxDetail] + "…" : text;
}
