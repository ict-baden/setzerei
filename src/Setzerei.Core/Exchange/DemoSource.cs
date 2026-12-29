// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Setzerei.Core.Data;

namespace Setzerei.Core.Exchange;

/// <summary>
/// Zweiter Server aus Software für die Demo: beantwortet auf <c>127.0.0.1</c> die drei Fragen eines Ziels aus einem vorbereiteten Verzeichnis.
/// Damit lässt sich der Abgleich ausprobieren, ohne einen weiteren Server zu starten.
/// </summary>
internal sealed class DemoSource : IAsyncDisposable
{
    private const int MaxHead = 16 * 1024;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, byte[]> _contents = new(StringComparer.Ordinal);
    private readonly Task _accepting;
    private volatile FeedManifest? _manifest;

    public DemoSource()
    {
        _listener.Start();
        _accepting = AcceptAsync();
    }

    /// <summary>Adresse; nur vom eigenen Rechner erreichbar.</summary>
    public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    /// <summary>Schlüssel, den diese Quelle annimmt.</summary>
    public string Key { get; } = Security.SecretKeys.New(Security.SecretKeys.SyncPrefix);

    /// <summary>Verzeichnis, das die Quelle ab jetzt zeigt.</summary>
    public FeedManifest? Manifest { get => _manifest; set => _manifest = value; }

    /// <summary>Nimmt einen Inhalt auf und nennt seine Prüfsumme.</summary>
    public string Put(byte[] content)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        lock (_contents) _contents[hash] = content;
        return hash;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
            _ = AnswerAsync(client, _stop.Token);
        }
    }

    private async Task AnswerAsync(TcpClient client, CancellationToken stop)
    {
        using var _ = client;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(Patience);
            var stream = client.GetStream();
            var (path, allowed) = await ReadAsync(stream, limit.Token);
            var (status, type, body) = Find(path, allowed);
            var head = $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), limit.Token);
            await stream.WriteAsync(body, limit.Token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Gegenseite ist weg oder die Demo endet
        }
    }

    private async Task<(string Path, bool Allowed)> ReadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHead];
        var length = 0;
        while (length < MaxHead && buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct);
            if (read == 0) break;
            length += read;
        }
        var lines = Encoding.ASCII.GetString(buffer, 0, length).Split("\r\n");
        var request = lines[0].Split(' ');
        return (request is ["GET", var path, ..] ? path : "", lines.Contains("Authorization: Bearer " + Key, StringComparer.OrdinalIgnoreCase));
    }

    private (string Status, string Type, byte[] Body) Find(string path, bool allowed)
    {
        const string Feed = "/api/v1/sync/feed/";
        if (!allowed) return Error("401 Unauthorized", ExchangeErrors.KeyInvalid);
        if (_manifest is { } manifest && path.StartsWith(Feed, StringComparison.Ordinal))
        {
            var what = path[Feed.Length..];
            if (what == "hello") return Json(manifest.Source);
            if (what == "manifest") return Json(manifest);
            lock (_contents)
            {
                if (what.StartsWith("content/", StringComparison.Ordinal) && _contents.TryGetValue(what["content/".Length..], out var content)) return ("200 OK", "application/octet-stream", content);
            }
        }
        return Error("404 Not Found", ExchangeErrors.NotOffered);
    }

    private static (string, string, byte[]) Json<T>(T value) => ("200 OK", "application/json", JsonSerializer.SerializeToUtf8Bytes(value, SetzereiJson.Column));

    private static (string, string, byte[]) Error(string status, ErrorCode code) =>
        (status, "application/json", JsonSerializer.SerializeToUtf8Bytes(new { error = new { code = code.Code, key = code.Key } }, SetzereiJson.Column));
}
