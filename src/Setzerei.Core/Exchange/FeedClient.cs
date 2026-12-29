// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Exchange;

/// <summary>Wohin ein Abgleich geht und womit er sich ausweist.</summary>
/// <param name="Url">Adresse ohne den Pfad der Schnittstelle.</param>
/// <param name="Key">Schlüssel im Klartext.</param>
/// <param name="Certificate">Fingerabdruck des einzigen Zertifikats, dem dann vertraut wird.</param>
internal sealed record FeedAddress(string Url, string Key, string? Certificate);

/// <summary>Öffnet Verbindungen zu Quellen; Prüfungen setzen hier eine andere ein.</summary>
internal class FeedTransport
{
    /// <summary>Verbindung, die Weiterleitungen nicht folgt: Der Schlüssel geht nur an die eingetragene Adresse.</summary>
    public virtual HttpMessageHandler Open(RemoteCertificateValidationCallback validate) => new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10), MaxResponseHeadersLength = 32, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = validate },
    };
}

/// <summary>Holt Verzeichnis und Inhalte von einer Quelle und übersetzt jedes Scheitern in einen Fehler, der sagt, was zu tun ist.</summary>
internal sealed class FeedClient(FeedTransport transport, ISettings settings, Clock clock)
{
    private const long MaxManifest = 256L * 1024 * 1024;

    /// <summary>Offene Verbindung zu einer Quelle, für viele Inhalte nacheinander.</summary>
    public async Task<FeedSession> OpenAsync(FeedAddress address, CancellationToken ct) => new(transport, address, (await settings.GetAsync<GeneralSettings>(ct)).InstanceName, clock);

    public async Task<FeedHello> HelloAsync(FeedAddress address, CancellationToken ct = default)
    {
        using var session = await OpenAsync(address, ct);
        return await session.HelloAsync(ct);
    }

    public async Task<FeedManifest> ManifestAsync(FeedAddress address, CancellationToken ct = default)
    {
        using var session = await OpenAsync(address, ct);
        return await session.ManifestAsync(ct);
    }

    /// <summary>Eine Verbindung.</summary>
    internal sealed class FeedSession : IDisposable
    {
        private readonly HttpClient _client;
        private readonly FeedAddress _address;
        private readonly Clock _clock;
        private SeenCertificate? _refused;

        public FeedSession(FeedTransport transport, FeedAddress address, string ownName, Clock clock)
        {
            (_address, _clock) = (address, clock);
            _client = new HttpClient(transport.Open(Validate)) { Timeout = Timeout.InfiniteTimeSpan };
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", address.Key);
            _client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"{ProductInfo.Name}/{ProductInfo.Version}");
            _client.DefaultRequestHeaders.TryAddWithoutValidation("X-Setzerei-Name", Uri.EscapeDataString(ownName));
        }

        public async Task<FeedHello> HelloAsync(CancellationToken ct) => Check(await JsonAsync<FeedHello>("hello", 64 * 1024, TimeSpan.FromSeconds(20), ct));

        public async Task<FeedManifest> ManifestAsync(CancellationToken ct)
        {
            // Erst die kurze Anfrage: Eine neuere Quelle kann ihr Verzeichnis anders aufbauen.
            await HelloAsync(ct);
            var manifest = await JsonAsync<FeedManifest>("manifest", MaxManifest, TimeSpan.FromMinutes(5), ct);
            Check(manifest.Source);
            return manifest;
        }

        /// <summary>Inhalt mit geprüfter Größe und Prüfsumme.</summary>
        public async Task<byte[]> ContentAsync(FeedRevision revision, CancellationToken ct)
        {
            var bytes = await GetAsync($"content/{revision.Sha256}", revision.Size, TimeSpan.FromMinutes(5), ct);
            if (bytes.Length != revision.Size || Convert.ToHexStringLower(SHA256.HashData(bytes)) != revision.Sha256) throw ExchangeErrors.Damaged.With(("expected", revision.Size), ("received", bytes.Length));
            return bytes;
        }

        public void Dispose() => _client.Dispose();

        private static FeedHello Check(FeedHello hello)
        {
            if (hello.Format > FeedService.Format) throw ExchangeErrors.TooNew.With(("name", hello.Name), ("version", hello.Version));
            if (!Ids.IsValid(hello.Instance)) throw ExchangeErrors.NotSetzerei.With(("url", hello.Name));
            return hello;
        }

        private async Task<T> JsonAsync<T>(string path, long max, TimeSpan limit, CancellationToken ct) where T : class
        {
            var bytes = await GetAsync(path, max, limit, ct);
            try
            {
                return JsonSerializer.Deserialize<T>(bytes, SetzereiJson.Column) ?? throw NotSetzerei();
            }
            catch (JsonException)
            {
                throw NotSetzerei();
            }
        }

        private async Task<byte[]> GetAsync(string path, long max, TimeSpan limit, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(limit);
            try
            {
                using var response = await _client.GetAsync($"{_address.Url}/api/v1/sync/feed/{path}", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode) throw await RefusedAsync(response, path, timeout.Token);
                if (response.Content.Headers.ContentLength > max) throw ExchangeErrors.AnswerTooLarge.With(("max", max / 1048576));
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
                {
                    if (buffer.Length + read > max) throw ExchangeErrors.AnswerTooLarge.With(("max", max / 1048576));
                    buffer.Write(chunk, 0, read);
                }
                return buffer.ToArray();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw Unreachable("timeout");
            }
            catch (HttpRequestException ex) when (_refused is { } seen && Contains<AuthenticationException>(ex))
            {
                throw ExchangeErrors.Certificate.With(("reason", new LocalizedText($"exchange.certificate.{seen.Reason}", new Dictionary<string, object?> { ["until"] = seen.Until, ["subject"] = seen.Subject, ["host"] = new Uri(_address.Url).Host })),
                    ("fingerprint", seen.Fingerprint), ("subject", seen.Subject), ("until", seen.Until));
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                throw Unreachable((ex.InnerException ?? ex).Message);
            }
        }

        private async Task<ApiException> RefusedAsync(HttpResponseMessage response, string path, CancellationToken ct)
        {
            string? code = null;
            if (response.Content.Headers.ContentType?.MediaType == "application/json" && response.Content.Headers.ContentLength is null or <= 65536)
            {
                try
                {
                    using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                    code = document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("code", out var value) ? value.GetString() : null;
                }
                catch (JsonException)
                {
                    // dann war es keine Setzerei
                }
            }
            if (code == ExchangeErrors.KeyInvalid.Code) return ExchangeErrors.KeyRejected.Error();
            if (code == ExchangeErrors.NotOffered.Code) return ExchangeErrors.NotOffered.Error();
            var status = (int)response.StatusCode;
            // Eine ältere Setzerei kennt den Abgleich nicht, ein fremder Server antwortet irgendetwas.
            if (status is 401 or 403 or 404 or 405 or (>= 300 and < 400) && code is null || path == "hello" && status == 404) return NotSetzerei();
            return ExchangeErrors.SourceFailed.With(("status", status), ("code", code));
        }

        private ApiException NotSetzerei() => ExchangeErrors.NotSetzerei.With(("url", _address.Url));

        private ApiException Unreachable(string detail) => ExchangeErrors.Unreachable.With(("url", _address.Url), ("detail", detail));

        private bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
        {
            if (certificate is null) return false;
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData()));
            if (_address.Certificate is { } pinned ? pinned == fingerprint : errors == SslPolicyErrors.None) return true;
            using var full = new X509Certificate2(certificate);
            var until = new DateTimeOffset(full.NotAfter.ToUniversalTime(), TimeSpan.Zero);
            var reason = _address.Certificate is not null ? "changed" : until < _clock.Now ? "expired" : errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) ? "name" : "untrusted";
            _refused = new SeenCertificate(reason, fingerprint, full.GetNameInfo(X509NameType.SimpleName, forIssuer: false) is { Length: > 0 } name ? name : full.Subject, until);
            return false;
        }

        private static bool Contains<T>(Exception? ex) where T : Exception
        {
            for (; ex is not null; ex = ex.InnerException) if (ex is T) return true;
            return false;
        }

        private sealed record SeenCertificate(string Reason, string Fingerprint, string Subject, DateTimeOffset Until);
    }
}
