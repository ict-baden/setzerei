// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Setzerei.Core;
using Setzerei.Core.Computers;

namespace Setzerei.Agent;

/// <summary>Der Server war nicht zu erreichen oder hat abgelehnt. Die Meldung ist für den Verwalter des Computers.</summary>
internal sealed class LinkException(string message, string? code = null, bool refused = false, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Fehlercode des Servers.</summary>
    public string? Code { get; } = code;

    /// <summary>Der Server hat die Anfrage verstanden und lehnt sie ab; gleich noch einmal zu fragen hilft nicht.</summary>
    public bool Refused { get; } = refused;

    /// <summary>Statuszeile der Antwort, wenn es eine gab.</summary>
    public HttpStatusCode? Status { get; init; }

    /// <summary>Fingerabdruck eines Zertifikats, dem dieser Rechner nicht traut.</summary>
    public string? Certificate { get; init; }
}

/// <summary>Verbindung zum Server, nur ausgehend: HTTPS mit Prüfung des Zertifikats, auf Wunsch über einen Proxy.</summary>
internal sealed class ServerLink : IDisposable
{
    private const long MaxAnswer = 512L * 1024 * 1024;
    private static readonly TimeSpan CallTime = TimeSpan.FromSeconds(30);
    private const int Part = 64 * 1024;

    /// <summary>So lange darf eine Übertragung stillstehen. Wie lange sie insgesamt dauert, ist gleich: Auf einer langsamen Leitung sind das Minuten.</summary>
    private static readonly TimeSpan StallTime = TimeSpan.FromSeconds(30);

    private readonly HttpClient _client;
    private readonly string _server;
    private string? _untrusted;

    /// <summary>Bereitet die Verbindung vor.</summary>
    /// <param name="connection">Adresse und Prüfung.</param>
    /// <param name="key">Schlüssel des Computers; ohne ihn gehen nur Anmeldung und Auskunft.</param>
    /// <param name="wire">Eigener Weg statt des Netzes, für Tests.</param>
    public ServerLink(AgentConnection connection, string? key, HttpMessageHandler? wire = null)
    {
        _server = connection.Server;
        _client = new HttpClient(wire ?? Wire(connection)) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = MaxAnswer };
        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Setzerei-Agent", AgentInfo.Version));
        if (key is not null) _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    private SocketsHttpHandler Wire(AgentConnection connection)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(5), DefaultProxyCredentials = CredentialCache.DefaultCredentials,
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, certificate, _, errors) => Trusts(connection.Fingerprint, certificate, errors) },
        };
        if (connection.Proxy is not null) handler.Proxy = new WebProxy(connection.Proxy) { UseDefaultCredentials = true };
        return handler;
    }

    /// <summary>Tauscht den Einmalcode gegen den Schlüssel dieses Computers.</summary>
    public Task<AgentEnrolled> EnrollAsync(AgentEnroll input, CancellationToken ct) => PostAsync<AgentEnrolled>("enroll", input, CallTime, ct);

    /// <summary>Fragt nach Arbeit; der Server antwortet, sobald es welche gibt, spätestens nach <see cref="AgentProtocol.Hold"/>.</summary>
    public Task<AgentWork> PollAsync(AgentPoll input, CancellationToken ct) => PostAsync<AgentWork>("poll", input, AgentProtocol.Hold + TimeSpan.FromSeconds(20), ct);

    /// <summary>Meldet Ergebnisse oder die Warteschlangen.</summary>
    public Task<AgentReceipt> ReportAsync(AgentReport input, TimeSpan? timeout, CancellationToken ct) => PostAsync<AgentReceipt>("report", input, timeout ?? CallTime, ct);

    /// <summary>
    /// Holt die Druckdaten eines Auftrags, ab dem ersten Byte, das noch fehlt. Bricht nur ab, wenn nichts mehr kommt; was bis dahin da war,
    /// bleibt in <paramref name="data"/>.
    /// </summary>
    public Task DataAsync(string order, PrintData data, CancellationToken ct) => GuardedAsync(async limit =>
    {
        limit.CancelAfter(CallTime);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_server}{AgentProtocol.Path}/orders/{Uri.EscapeDataString(order)}/data");
        if (data.Length > 0) request.Headers.Range = new RangeHeaderValue(data.Length, null);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != data.Length) data.Clear(); // von vorn, z. B. bei einem älteren Server
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent)) throw await RefusalAsync(response, limit.Token);
        if (response.StatusCode == HttpStatusCode.PartialContent && data.Length == 0) throw new LinkException($"Der Server {_server} schickt einen anderen Teil der Druckdaten als verlangt.");
        data.Expect(response.Content.Headers.ContentLength is { } rest ? data.Length + rest : null);
        if (data.Total > MaxAnswer) throw new LinkException("Die Druckdaten sind zu groß.");
        await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
        var part = new byte[Part];
        while (true)
        {
            limit.CancelAfter(StallTime);
            var count = await stream.ReadAsync(part, limit.Token);
            if (count == 0) break;
            if (data.Length + count > MaxAnswer) throw new LinkException("Die Druckdaten sind zu groß.");
            data.Append(part.AsSpan(0, count));
        }
        if (data.Length < data.Total) throw new LinkException($"Die Verbindung zu {_server} ist abgerissen.");
        data.Complete();
        return true;
    }, ct);

    /// <summary>
    /// Fragt, was der Server über diesen Computer weiß, ohne etwas zu übernehmen. <c>null</c>, wenn er diese Auskunft noch nicht kennt.
    /// </summary>
    public async Task<AgentStatus?> StatusAsync(string? boot, CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Get, $"status?min={AgentProtocol.Oldest}&max={AgentProtocol.Version}{(boot is null ? "" : "&boot=" + Uri.EscapeDataString(boot))}", null, TimeSpan.FromSeconds(10), ct);
            return await ReadAsync<AgentStatus>(response, ct);
        }
        catch (LinkException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Fassung des Servers; braucht keinen Schlüssel.</summary>
    public async Task<string?> ServerVersionAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/v1/info", null, TimeSpan.FromSeconds(10), ct);
        var info = await ReadAsync<JsonObject>(response, ct);
        return info["version"]?.ToString();
    }

    public void Dispose() => _client.Dispose();

    private async Task<T> PostAsync<T>(string path, object body, TimeSpan timeout, CancellationToken ct)
    {
        using var content = new StringContent(JsonSerializer.Serialize(body, SetzereiJson.Column), Encoding.UTF8, "application/json");
        using var response = await SendAsync(HttpMethod.Post, path, content, timeout, ct);
        return await ReadAsync<T>(response, ct);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(await response.Content.ReadAsByteArrayAsync(ct), SetzereiJson.Column) ?? throw new JsonException();
        }
        catch (JsonException ex)
        {
            throw new LinkException("Unter dieser Adresse antwortet keine Setzerei (die Antwort ist nicht lesbar). Bitte Adresse und Proxy prüfen.", inner: ex);
        }
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, TimeSpan timeout, CancellationToken ct) => GuardedAsync(async limit =>
    {
        limit.CancelAfter(timeout);
        using var request = new HttpRequestMessage(method, _server + (path[0] == '/' ? path : $"{AgentProtocol.Path}/{path}")) { Content = content };
        var response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, limit.Token);
        if (response.StatusCode == HttpStatusCode.OK) return response;
        using (response) throw await RefusalAsync(response, ct);
    }, ct);

    /// <summary>Führt eine Anfrage aus und macht aus jedem Fehler der Leitung eine Meldung für den Verwalter.</summary>
    private async Task<T> GuardedAsync<T>(Func<CancellationTokenSource, Task<T>> call, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _untrusted = null;
        try
        {
            return await call(limit);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LinkException($"Der Server {_server} antwortet nicht rechtzeitig.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            if (_untrusted is { } seen) throw new LinkException($"Dem Zertifikat des Servers {_server} vertraut dieser Rechner nicht.", inner: ex) { Certificate = seen };
            if (ex.InnerException is AuthenticationException) throw new LinkException($"Mit {_server} kommt keine verschlüsselte Verbindung zustande: {ex.InnerException.Message}", inner: ex);
            throw new LinkException($"Der Server {_server} ist nicht erreichbar: {ex.Message}", inner: ex);
        }
    }

    private async Task<LinkException> RefusalAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string? code = null;
        JsonObject? args = null;
        try
        {
            var body = JsonNode.Parse(await response.Content.ReadAsByteArrayAsync(ct)) as JsonObject;
            var error = body?["error"] as JsonObject ?? body;
            code = error?["code"]?.ToString();
            args = error?["args"] as JsonObject;
        }
        catch (JsonException)
        {
            // keine Antwort der Setzerei, z. B. die Fehlerseite eines Proxys
        }
        var status = (int)response.StatusCode;
        var message = code switch
        {
            "SET-3100" => "Der Server kennt den Schlüssel dieses Computers nicht mehr. Bitte in der Setzerei einen neuen Code erzeugen und den Computer neu verbinden.",
            "SET-3101" => "Der Computer ist in der Setzerei gesperrt.",
            "SET-3102" => "Ein anderer Rechner benutzt gerade denselben Schlüssel. Jeder Computer braucht eine eigene Anmeldung; wurde dieser kopiert, bitte neu verbinden.",
            "SET-3103" => "Den Code gibt es nicht, er ist abgelaufen oder schon benutzt. Bitte in der Setzerei einen neuen erzeugen.",
            "SET-1008" => "Der Server hat von hier oder insgesamt zu viele falsche Codes bekommen. Bitte in einer Minute noch einmal versuchen; ein richtiger Code bleibt gültig.",
            "SET-3104" => $"Der Agent {AgentInfo.Version} passt nicht zum Server {args?["server"]}. Bitte den Agenten dieser Fassung einsetzen.",
            null when status is 301 or 302 or 307 or 308 => $"Der Server leitet weiter nach {response.Headers.Location}. Bitte diese Adresse angeben.",
            null when status == 407 => "Der Proxy verlangt eine Anmeldung.",
            null when status == 404 => $"Unter {_server} antwortet keine Setzerei, oder sie ist zu alt für Agenten.",
            _ => $"Der Server antwortet mit {status}{(code is null ? "" : $" ({code})")}.",
        };
        return new LinkException(message, code, refused: code is "SET-3100" or "SET-3101" or "SET-3102" or "SET-3103" or "SET-3104") { Status = response.StatusCode };
    }

    private bool Trusts(string? pin, X509Certificate? certificate, SslPolicyErrors errors)
    {
        if (certificate is null) return false;
        var seen = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
        if (pin is null ? errors == SslPolicyErrors.None : string.Equals(pin, seen, StringComparison.OrdinalIgnoreCase)) return true;
        _untrusted = seen;
        return false;
    }
}
