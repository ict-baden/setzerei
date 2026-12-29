// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Net.Http.Headers;
using Setzerei.Core;
using Setzerei.Core.Approval;
using Setzerei.Core.Clients;
using Setzerei.Core.Data;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Hosting;

/// <summary>
/// Das Netzlaufwerk unter <c>/dav</c> (WebDAV nach RFC 4918, Klassen 1 und 2). Hier steht nur das Protokoll; was eine Anfrage in der Ablage
/// bedeutet, entscheidet <see cref="DriveService"/>. Angemeldet wird je Gerät mit eigenem Kennwort, nie mit dem des Kontos oder dem Cookie des
/// Browsers, und nur verschlüsselt oder vom selben Rechner.
/// </summary>
internal sealed class WebDav(RequestDelegate next, DriveService drive, DeviceKeyService devices, SetupService setup)
{
    public const string Root = "dav";

    private const string Allowed = "OPTIONS, PROPFIND, PROPPATCH, MKCOL, GET, HEAD, PUT, DELETE, COPY, MOVE, LOCK, UNLOCK";
    private const string HelpPage = "/#/verbinden";

    private static readonly FileExtensionContentTypeProvider Types = new();

    /// <summary>
    /// Anfragen, die das Netzlaufwerk angehen. Windows und manche Programme fragen erst die Wurzel des Servers, bevor sie den Pfad ansehen.
    /// </summary>
    public static bool IsMeant(HttpContext context) =>
        context.Request.Path.StartsWithSegments("/" + Root) || (context.Request.Path.Value is "/" or "" && context.Request.Method is "OPTIONS" or "PROPFIND");

    /// <summary>Hängt das Netzlaufwerk vor alles, was nur Seiten und API brauchen (Komprimieren, Texte, Endpunkte).</summary>
    public static void Use(IApplicationBuilder app) => app.UseWhen(IsMeant, branch =>
    {
        branch.UseMiddleware<WebDavErrors>();
        branch.UseMiddleware<HostCheck>();
        branch.UseMiddleware<WebDav>();
    });

    public async Task InvokeAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        if (!(await drive.SettingsAsync(ct)).Enabled)
        {
            if (context.Request.Path.StartsWithSegments("/" + Root)) throw CommonErrors.NotFound.Error();
            await next(context); // die Wurzel gehört dann wieder der Oberfläche
            return;
        }
        if (await setup.IsRequiredAsync(ct)) throw CommonErrors.SetupRequired.Error();
        var request = context.Request;
        if (IsBrowser(request))
        {
            // Ein Browser ist hier falsch. Einem Menschen hilft die Seite mit der Anleitung; fremde Seiten sollen keine Anmeldung auslösen.
            if (!HttpMethods.IsGet(request.Method) || request.Headers["Sec-Fetch-Mode"] != "navigate") throw CommonErrors.CrossSite.Error();
            context.Response.Redirect(HelpPage);
            return;
        }
        if (RequestConnection.IsInsecure(context)) throw ClientErrors.Insecure.Error(); // ohne Aufforderung: Sonst schickte das Programm das Kennwort lesbar
        context.Response.Headers["DAV"] = "1, 2";
        context.Response.Headers["MS-Author-Via"] = "DAV";
        if (HttpMethods.IsOptions(request.Method))
        {
            context.Response.Headers.Allow = Allowed;
            context.Response.ContentLength = 0;
            return;
        }
        var user = await SignInAsync(context, ct);
        if (user is null) return;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(await drive.LanguageAsync(user, ct)); // gilt nur für diese Anfrage
        var path = PathOf(request.Path);
        if (path is null)
        {
            await RootAsync(context, ct);
            return;
        }
        switch (request.Method.ToUpperInvariant())
        {
            case "PROPFIND": await FindAsync(context, user, path, ct); break;
            case "GET": await GetAsync(context, user, path, ct); break;
            case "HEAD": await HeadAsync(context, user, path, ct); break;
            case "PUT": await PutAsync(context, user, path, ct); break;
            case "DELETE": await drive.DeleteAsync(user, path, Conditions(request), ct); context.Response.StatusCode = StatusCodes.Status204NoContent; break;
            case "MKCOL": await CreateFolderAsync(context, user, path, ct); break;
            case "COPY": await TransferAsync(context, user, path, copy: true, ct); break;
            case "MOVE": await TransferAsync(context, user, path, copy: false, ct); break;
            case "PROPPATCH": await PatchAsync(context, user, path, ct); break;
            case "LOCK": await LockAsync(context, user, path, ct); break;
            case "UNLOCK": await UnlockAsync(context, user, path, ct); break;
            default: throw new DriveMethodException();
        }
    }

    /// <summary>
    /// Die Anfrage kommt aus einer Webseite oder der Adresszeile. Programme auf Node.js schicken <c>Sec-Fetch-Mode</c> auch, aber nie, woher sie
    /// kommen, und das Kennwort gleich mit; ein Browser nennt immer <c>Sec-Fetch-Site</c> oder <c>Origin</c>.
    /// </summary>
    private static bool IsBrowser(HttpRequest request)
    {
        var headers = request.Headers;
        if (headers.ContainsKey("Sec-Fetch-Site") || headers.ContainsKey("Origin") || headers["Sec-Fetch-Mode"] == "navigate") return true;
        return headers.ContainsKey("Sec-Fetch-Mode") && headers.Authorization.Count == 0;
    }

    // ---- Methoden ----

    private async Task FindAsync(HttpContext context, DriveUser user, IReadOnlyList<string> path, CancellationToken ct)
    {
        var query = DavQuery.Read(await XmlBodyAsync(context, ct));
        // Ohne Angabe meint RFC 4918 „unendlich“. Das verweigert dieser Server wie dort vorgesehen; bei Dateien ist es dasselbe wie 0.
        var depth = context.Request.Headers["Depth"].ToString();
        var entries = await drive.ListAsync(user, path, depth == "1", ct);
        if (depth is not ("0" or "1") && entries[0].Item.Folder)
        {
            await DavXml.ErrorAsync(context, StatusCodes.Status403Forbidden, "propfind-finite-depth", ct);
            return;
        }
        await DavXml.MultiStatusAsync(context, writer =>
        {
            foreach (var entry in entries) DavXml.Response(writer, Href(entry.Item), entry, query);
        }, ct);
    }

    /// <summary>Die Wurzel des Servers kennt nur das Laufwerk.</summary>
    private static async Task RootAsync(HttpContext context, CancellationToken ct)
    {
        if (context.Request.Method != "PROPFIND") throw new DriveMethodException();
        var query = DavQuery.Read(await XmlBodyAsync(context, ct));
        DriveEntry Folder(params string[] path) => new(new DriveItem { Path = path, Folder = true, InLibrary = true, Id = "", CreatedAt = DateTimeOffset.UnixEpoch, ModifiedAt = DateTimeOffset.UnixEpoch }, null, []);
        await DavXml.MultiStatusAsync(context, writer =>
        {
            DavXml.Response(writer, "/", Folder(), query);
            if (context.Request.Headers["Depth"] != "0") DavXml.Response(writer, $"/{Root}/", Folder(Root), query);
        }, ct);
    }

    private async Task GetAsync(HttpContext context, DriveUser user, IReadOnlyList<string> path, CancellationToken ct)
    {
        var (item, bytes) = await drive.ReadAsync(user, path, true, ct);
        if (item.Folder) throw new DriveMethodException();
        Describe(context, item);
        // Teilstücke, „nur wenn geändert“ und der Rest von RFC 9110
        await TypedResults.Bytes(bytes, TypeOf(item.Name), enableRangeProcessing: true, lastModified: item.ModifiedAt, entityTag: new EntityTagHeaderValue(item.Tag!)).ExecuteAsync(context);
    }

    private async Task HeadAsync(HttpContext context, DriveUser user, IReadOnlyList<string> path, CancellationToken ct)
    {
        var (item, _) = await drive.ReadAsync(user, path, false, ct);
        Describe(context, item);
        if (item.Folder) return;
        context.Response.ContentType = TypeOf(item.Name);
        context.Response.ContentLength = item.Size;
        context.Response.Headers.ETag = item.Tag;
        context.Response.Headers.AcceptRanges = "bytes";
        context.Response.GetTypedHeaders().LastModified = item.ModifiedAt;
    }

    private async Task PutAsync(HttpContext context, DriveUser user, IReadOnlyList<string> path, CancellationToken ct)
    {
        if (context.Request.Headers.ContentRange.Count > 0) throw CommonErrors.BadRequest.With(("name", "Content-Range")); // RFC 9110, 14.5: Teilstücke sind hier nicht gemeint
        var max = await drive.MaxBytesAsync(ct);
        ApiException TooLarge() => LibraryErrors.FileTooLarge.With(("name", path.Count == 0 ? "" : path[^1]), ("max", max / (1024 * 1024)));
        if (context.Request.ContentLength > max) throw TooLarge();
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature) feature.MaxRequestBodySize = max;
        byte[] bytes;
        try
        {
            using var buffer = new MemoryStream((int)Math.Min(context.Request.ContentLength ?? 0, max));
            await context.Request.Body.CopyToAsync(buffer, ct);
            bytes = buffer.ToArray();
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            throw TooLarge();
        }
        var (created, item) = await drive.SaveAsync(user, path, bytes, Conditions(context.Request), ct);
        context.Response.Headers.ETag = item.Tag;
        context.Response.StatusCode = created ? StatusCodes.Status201Created : StatusCodes.Status204NoContent;
    }

    private async Task CreateFolderAsync(HttpContext context, DriveUser user, IReadOnlyList<string> path, CancellationToken ct)
    {
        if ((await BodyAsync(context, ct)).Length > 0) throw CommonErrors.UnsupportedMedia.Error();
        await drive.CreateFolderAsync(user, path, Conditions(context.Request), ct);
        context.Response.StatusCode = StatusCodes.Status201Created;
    }

    private async Task TransferAsync(HttpContext context, DriveUser user, IReadOnlyList<string> path, bool copy, CancellationToken ct)
    {
        var headers = context.Request.Headers;
        var target = Destination(context);
        if (target is null)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway; // RFC 4918, 9.8.5: ein anderer Server
            return;
        }
        var overwrite = !string.Equals(headers["Overwrite"], "F", StringComparison.OrdinalIgnoreCase);
        var created = copy
            ? await drive.CopyAsync(user, path, target, overwrite, headers["Depth"] != "0", Conditions(context.Request), ct)
            : await drive.MoveAsync(user, path, target, overwrite, Conditions(context.Request), ct);
        context.Response.StatusCode = created ? StatusCodes.Status201Created : StatusCodes.Status204NoContent;
    }

    private async Task PatchAsync(HttpContext context, DriveUser user, IReadOnlyList<string> path, CancellationToken ct)
    {
        var changes = DavXml.ReadChanges(await XmlBodyAsync(context, ct) ?? throw CommonErrors.BadRequest.Error());
        // Entweder alles oder nichts (RFC 4918, 9.2). Was der Server selbst bestimmt, lässt sich nicht setzen.
        var refused = changes.Any(c => c.Namespace == DavXml.Dav);
        if (!refused) await drive.SetPropertiesAsync(user, path, [.. changes.Where(c => c.Namespace != DavXml.Windows)], Conditions(context.Request), ct);
        var item = (await drive.ListAsync(user, path, false, ct))[0].Item;
        await DavXml.MultiStatusAsync(context, writer => DavXml.Changed(writer, Href(item), changes, refused), ct);
    }

    private async Task LockAsync(HttpContext context, DriveUser user, IReadOnlyList<string> path, CancellationToken ct)
    {
        var seconds = Timeout(context.Request.Headers["Timeout"].ToString());
        var conditions = Conditions(context.Request);
        if (await XmlBodyAsync(context, ct) is not { } body)
        {
            await DavXml.LockAsync(context, Href(path), await drive.RefreshAsync(user, path, seconds, conditions, ct), ct);
            return;
        }
        var (exclusive, owner) = DavXml.ReadLock(body);
        if (!exclusive)
        {
            await DavXml.ErrorAsync(context, StatusCodes.Status403Forbidden, "lock-scope-not-supported", ct); // supportedlock nennt nur „exclusive“
            return;
        }
        var (created, held) = await drive.LockAsync(user, path, owner, seconds, conditions, ct);
        context.Response.StatusCode = created ? StatusCodes.Status201Created : StatusCodes.Status200OK;
        context.Response.Headers["Lock-Token"] = $"<{held.Token}>";
        await DavXml.LockAsync(context, Href(path), held, ct);
    }

    private async Task UnlockAsync(HttpContext context, DriveUser user, IReadOnlyList<string> path, CancellationToken ct)
    {
        var token = context.Request.Headers["Lock-Token"].ToString().Trim();
        if (token.Length < 3 || token[0] != '<' || token[^1] != '>') throw CommonErrors.BadRequest.With(("name", "Lock-Token"));
        if (await drive.UnlockAsync(user, path, token[1..^1], ct)) context.Response.StatusCode = StatusCodes.Status204NoContent;
        else await DavXml.ErrorAsync(context, StatusCodes.Status409Conflict, "lock-token-matches-request-uri", ct);
    }

    // ---- Anfrage lesen ----

    private async Task<DriveUser?> SignInAsync(HttpContext context, CancellationToken ct)
    {
        const string scheme = "Basic ";
        var header = context.Request.Headers.Authorization.ToString();
        if (header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            var text = "";
            try { text = Encoding.UTF8.GetString(Convert.FromBase64String(header[scheme.Length..].Trim())); } catch (FormatException) { /* gilt wie ein falsches Kennwort */ }
            var colon = text.IndexOf(':');
            try
            {
                var agent = context.Request.Headers.UserAgent.ToString();
                return new DriveUser(await devices.AuthenticateAsync(colon < 0 ? "" : text[..colon], colon < 0 ? "" : text[(colon + 1)..], RequestConnection.Address(context), agent.Length == 0 ? null : agent, ct));
            }
            catch (ApiException ex) when (ex.Status == StatusCodes.Status401Unauthorized)
            {
                // gleiche Antwort wie ohne Anmeldung
            }
        }
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = $"Basic realm=\"{ProductInfo.Name}\", charset=\"UTF-8\"";
        return null;
    }

    /// <summary>Namen hinter <c>/dav</c>; <c>null</c> für die Wurzel des Servers. macOS schickt Umlaute zerlegt, gespeichert sind sie zusammengesetzt.</summary>
    private static IReadOnlyList<string>? PathOf(PathString path) =>
        path.StartsWithSegments("/" + Root, out var rest) ? [.. (rest.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Normalize(NormalizationForm.FormC))] : null;

    /// <summary>Ziel von COPY und MOVE; <c>null</c>, wenn es nicht auf diesem Laufwerk liegt.</summary>
    private static IReadOnlyList<string>? Destination(HttpContext context)
    {
        var text = context.Request.Headers["Destination"].ToString();
        if (text.Length == 0) throw CommonErrors.BadRequest.With(("name", "Destination"));
        return Local(context.Request, text);
    }

    /// <summary>Pfad zu einer Adresse aus einer Kopfzeile. Schema und Port zählen nicht: Hinter einem Proxy sieht der Server beides womöglich anders.</summary>
    private static IReadOnlyList<string>? Local(HttpRequest request, string address)
    {
        if (address.StartsWith('/')) address = $"http://{request.Host.Host}{address}";
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !string.Equals(uri.Host, new Uri($"http://{request.Host.Host}").Host, StringComparison.OrdinalIgnoreCase)) return null;
        return PathOf(PathString.FromUriComponent(uri));
    }

    private static DriveConditions Conditions(HttpRequest request) => new()
    {
        Match = Tags(request.Headers.IfMatch.ToString()), NoneMatch = Tags(request.Headers.IfNoneMatch.ToString()), Lists = DavIf.Parse(request.Headers["If"].ToString(), address => Local(request, address)),
    };

    private static IReadOnlyList<string> Tags(string text) => text.Trim() is { Length: > 0 } value ? value == "*" ? ["*"] : [.. EntityTagHeaderValue.TryParseList([value], out var tags) ? tags.Where(t => !t.IsWeak).Select(t => t.Tag.ToString()).DefaultIfEmpty("-") : ["-"]] : [];

    private static int? Timeout(string text)
    {
        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Equals("Infinite", StringComparison.OrdinalIgnoreCase)) return DriveLocks.MaxSeconds;
            if (part.StartsWith("Second-", StringComparison.OrdinalIgnoreCase) && long.TryParse(part.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return (int)Math.Min(seconds, DriveLocks.MaxSeconds);
        }
        return null;
    }

    private static async Task<byte[]> BodyAsync(HttpContext context, CancellationToken ct)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature) feature.MaxRequestBodySize = DavXml.MaxBody;
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private static async Task<System.Xml.Linq.XElement?> XmlBodyAsync(HttpContext context, CancellationToken ct) => DavXml.Parse(await BodyAsync(context, ct));

    // ---- Antwort ----

    private static void Describe(HttpContext context, DriveItem item)
    {
        context.Response.Headers.CacheControl = "private, no-cache";
        if (!item.Folder) context.Response.Headers.ContentDisposition = "attachment"; // nie im Browser anzeigen: Hochgeladenes HTML und SVG liefe sonst unter dieser Adresse
    }

    public static string TypeOf(string name) => Types.TryGetContentType(name, out var type) ? type : "application/octet-stream";

    private static string Href(DriveItem item) => Href(item.Path) + (item.Folder && item.Path.Count > 0 ? "/" : "");

    private static string Href(IReadOnlyList<string> path) => $"/{Root}/{string.Join('/', path.Select(Uri.EscapeDataString))}";
}

/// <summary>Macht aus Fehlern Antworten, wie Programme sie über WebDAV erwarten.</summary>
internal sealed class WebDavErrors(RequestDelegate next, Db db, ITexts texts, ILogger<WebDav> log)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception ex) when (context.RequestAborted.IsCancellationRequested)
        {
            log.LogDebug("Anfrage {Path} abgebrochen: {Message}", context.Request.Path, ex.Message);
        }
        catch (Exception ex)
        {
            if (context.Response.HasStarted)
            {
                log.LogError(ex, "Antwort auf {Method} {Path} brach nach ihrem Beginn ab.", context.Request.Method, context.Request.Path);
                context.Abort();
                return;
            }
            var (status, condition, error) = Translate(context, ex);
            context.Response.Clear();
            if (status == StatusCodes.Status405MethodNotAllowed) context.Response.Headers.Allow = "OPTIONS, PROPFIND, PROPPATCH, GET, HEAD, PUT, DELETE, COPY, MOVE, LOCK, UNLOCK";
            if (error?.Args.TryGetValue("retryAfter", out var wait) == true && wait is int seconds) context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            await DavXml.ErrorAsync(context, status, condition, context.RequestAborted, error?.Code, error is null ? null : texts.Get(RequestLanguage.Of(context), Shown(error).Key, Shown(error).Args));
        }
    }

    /// <summary>Bei Fehlern an Eingaben den am Feld; „Eingaben prüfen“ sagt hier nichts.</summary>
    private static FieldError Shown(ApiException error) => error.Fields?.Values.SelectMany(f => f).FirstOrDefault() ?? new FieldError(error.Key, error.Args);

    private (int Status, string? Condition, ApiException? Error) Translate(HttpContext context, Exception exception)
    {
        switch (exception)
        {
            case DrivePreconditionException: return (StatusCodes.Status412PreconditionFailed, null, null);
            case DriveNoParentException: return (StatusCodes.Status409Conflict, null, null);
            case DriveMethodException: return (StatusCodes.Status405MethodNotAllowed, null, null);
            case BadHttpRequestException bad: return (bad.StatusCode, null, null);
            case ApiException { Status: < 500 } or ApiException { Status: StatusCodes.Status503ServiceUnavailable } or ApiException { Status: StatusCodes.Status507InsufficientStorage }:
                var error = (ApiException)exception;
                return (StatusOf(error), StatusOf(error) == StatusCodes.Status423Locked ? "lock-token-submitted" : null, error);
        }
        if (db.IsUnavailable(exception))
        {
            log.LogWarning("{Method} {Path}: Datenbank nicht verfügbar: {Message}", context.Request.Method, context.Request.Path, exception.Message);
            return (StatusCodes.Status503ServiceUnavailable, null, CommonErrors.Unavailable.Error());
        }
        log.LogError(exception, "{Method} {Path} ist gescheitert (Anfrage {RequestId}).", context.Request.Method, context.Request.Path, context.TraceIdentifier);
        return (StatusCodes.Status500InternalServerError, null, null);
    }

    private static int StatusOf(ApiException error) => error.Code switch
    {
        _ when error.Code == LibraryErrors.CheckedOut.Code || error.Code == ApprovalErrors.InReview.Code || error.Code == ExchangeErrors.Protected.Code => StatusCodes.Status423Locked, // Programme öffnen dann schreibgeschützt
        _ when error.Code == LibraryErrors.TypeNotAllowed.Code => StatusCodes.Status415UnsupportedMediaType,
        _ when error.Code == CommonErrors.Changed.Code => StatusCodes.Status412PreconditionFailed,
        _ when error.Code == CommonErrors.Invalid.Code => StatusCodes.Status403Forbidden,
        _ when error.Code == CommonErrors.UnknownHost.Code => StatusCodes.Status400BadRequest,
        _ => error.Status,
    };
}
