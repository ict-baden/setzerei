// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Setzerei.Core;
using Setzerei.Core.Clients;

namespace Setzerei.Hosting;

/// <summary>Was ein PROPFIND wissen will.</summary>
/// <param name="All">Alle Eigenschaften.</param>
/// <param name="NamesOnly">Nur ihre Namen.</param>
/// <param name="Wanted">Ausdrücklich genannte.</param>
internal sealed record DavQuery(bool All, bool NamesOnly, IReadOnlyList<XName> Wanted)
{
    private const int MaxWanted = 200;

    public static DavQuery Read(XElement? body)
    {
        if (body is null) return new DavQuery(true, false, []);
        if (body.Name != DavXml.D + "propfind") throw CommonErrors.BadRequest.Error();
        if (body.Element(DavXml.D + "propname") is not null) return new DavQuery(false, true, []);
        if (body.Element(DavXml.D + "prop") is { } prop) return new DavQuery(false, false, [.. prop.Elements().Select(e => e.Name).Distinct().Take(MaxWanted)]);
        return body.Element(DavXml.D + "allprop") is not null ? new DavQuery(true, false, [.. body.Element(DavXml.D + "include")?.Elements().Select(e => e.Name).Take(MaxWanted) ?? []]) : throw CommonErrors.BadRequest.Error();
    }
}

/// <summary>Liest und schreibt das XML von WebDAV.</summary>
internal static class DavXml
{
    public const string Dav = "DAV:";

    /// <summary>Dateizeiten und Attribute von Windows. Sie gelten für ein Laufwerk, nicht für eine Ablage; angenommen und nicht aufgehoben.</summary>
    public const string Windows = "urn:schemas-microsoft-com:";

    public const int MaxBody = 64 * 1024;

    private const int MaxOwner = 1000;

    public static readonly XNamespace D = Dav;

    private static readonly string[] Live = ["creationdate", "displayname", "getcontentlength", "getcontenttype", "getetag", "getlastmodified", "resourcetype", "supportedlock", "lockdiscovery"];

    // ---- Lesen ----

    /// <summary>Wurzel des Rumpfes oder <c>null</c> ohne Rumpf. Keine DTD: Sie könnte fremde Dateien einbinden oder sich endlos aufblähen.</summary>
    public static XElement? Parse(byte[] body)
    {
        if (body.Length == 0) return null;
        try
        {
            return SafeXml.Load(body, maxDepth: 50, MaxBody, CancellationToken.None);
        }
        catch (XmlException)
        {
            throw CommonErrors.BadRequest.Error();
        }
    }

    public static (bool Exclusive, string? Owner) ReadLock(XElement body)
    {
        if (body.Name != D + "lockinfo" || body.Element(D + "locktype")?.Element(D + "write") is null || body.Element(D + "lockscope") is not { } scope) throw CommonErrors.BadRequest.Error();
        var owner = body.Element(D + "owner") is { } given ? string.Concat(given.Nodes().Select(n => n.ToString(SaveOptions.DisableFormatting))) : null;
        return (scope.Element(D + "exclusive") is not null, string.IsNullOrWhiteSpace(owner) || owner.Length > MaxOwner ? null : owner);
    }

    /// <summary>Setzen und Entfernen in der Reihenfolge der Anfrage.</summary>
    public static IReadOnlyList<DriveProperty> ReadChanges(XElement body)
    {
        if (body.Name != D + "propertyupdate") throw CommonErrors.BadRequest.Error();
        return
        [
            .. from step in body.Elements()
               where step.Name == D + "set" || step.Name == D + "remove"
               from property in step.Elements(D + "prop").Elements()
               select new DriveProperty(property.Name.NamespaceName, property.Name.LocalName, step.Name == D + "remove" ? null : new XElement(property.Name, property.Attributes().Where(a => a.Name == XNamespace.Xml + "lang"), property.Nodes()).ToString(SaveOptions.DisableFormatting)),
        ];
    }

    // ---- Schreiben ----

    public static async Task MultiStatusAsync(HttpContext context, Action<XmlWriter> responses, CancellationToken ct) => await SendAsync(context, StatusCodes.Status207MultiStatus, writer =>
    {
        writer.WriteStartElement("D", "multistatus", Dav);
        responses(writer);
        writer.WriteEndElement();
    }, ct);

    /// <summary>Fehler mit der Bedingung nach RFC 4918, 16, und dem Grund dieses Servers.</summary>
    public static async Task ErrorAsync(HttpContext context, int status, string? condition, CancellationToken ct, string? code = null, string? message = null)
    {
        if (code is not null) context.Response.Headers["X-Setzerei-Error"] = code;
        if (condition is null && message is null || HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.StatusCode = status;
            return;
        }
        await SendAsync(context, status, writer =>
        {
            writer.WriteStartElement("D", "error", Dav);
            if (condition is not null) writer.WriteElementString("D", condition, Dav, null);
            if (message is not null)
            {
                writer.WriteStartElement("S", "message", "urn:setzerei");
                if (code is not null) writer.WriteAttributeString("code", code);
                writer.WriteString(message);
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
        }, ct);
    }

    public static Task LockAsync(HttpContext context, string href, DriveLock held, CancellationToken ct) => SendAsync(context, context.Response.StatusCode, writer =>
    {
        writer.WriteStartElement("D", "prop", Dav);
        Discovery(writer, href, held);
        writer.WriteEndElement();
    }, ct);

    public static void Response(XmlWriter writer, string href, DriveEntry entry, DavQuery query)
    {
        writer.WriteStartElement("D", "response", Dav);
        writer.WriteElementString("D", "href", Dav, href);
        var found = new List<Action>();
        var missing = new List<XName>();
        var live = Live.Where(n => !entry.Item.Folder || n is not ("getcontentlength" or "getcontenttype" or "getetag"));
        if (query.All || query.NamesOnly)
        {
            foreach (var name in live) found.Add(() => WriteLive(writer, name, href, entry, query.NamesOnly));
            foreach (var property in entry.Properties) found.Add(() => WriteDead(writer, property, query.NamesOnly));
        }
        foreach (var name in query.Wanted)
        {
            if (name.Namespace == D && live.Contains(name.LocalName))
            {
                if (!query.All) found.Add(() => WriteLive(writer, name.LocalName, href, entry, false));
            }
            else if (entry.Properties.FirstOrDefault(p => p.Namespace == name.NamespaceName && p.Name == name.LocalName) is { } property)
            {
                if (!query.All) found.Add(() => WriteDead(writer, property, false));
            }
            else missing.Add(name);
        }
        if (found.Count > 0 || missing.Count == 0) Status(writer, "HTTP/1.1 200 OK", () => found.ForEach(f => f()));
        if (missing.Count > 0) Status(writer, "HTTP/1.1 404 Not Found", () => missing.ForEach(n => Empty(writer, n.NamespaceName, n.LocalName)));
        writer.WriteEndElement();
    }

    /// <summary>Ergebnis eines PROPPATCH.</summary>
    public static void Changed(XmlWriter writer, string href, IReadOnlyList<DriveProperty> changes, bool refused)
    {
        writer.WriteStartElement("D", "response", Dav);
        writer.WriteElementString("D", "href", Dav, href);
        var own = changes.Where(c => c.Namespace == Dav).ToList();
        var others = changes.Where(c => c.Namespace != Dav).ToList();
        if (own.Count > 0) Status(writer, "HTTP/1.1 403 Forbidden", () => own.ForEach(c => Empty(writer, c.Namespace, c.Name)), "cannot-modify-protected-property");
        if (others.Count > 0 || own.Count == 0) Status(writer, refused ? "HTTP/1.1 424 Failed Dependency" : "HTTP/1.1 200 OK", () => others.ForEach(c => Empty(writer, c.Namespace, c.Name)));
        writer.WriteEndElement();
    }

    private static void Status(XmlWriter writer, string status, Action properties, string? condition = null)
    {
        writer.WriteStartElement("D", "propstat", Dav);
        writer.WriteStartElement("D", "prop", Dav);
        properties();
        writer.WriteEndElement();
        writer.WriteElementString("D", "status", Dav, status);
        if (condition is not null)
        {
            writer.WriteStartElement("D", "error", Dav);
            writer.WriteElementString("D", condition, Dav, null);
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
    }

    private static void WriteLive(XmlWriter writer, string name, string href, DriveEntry entry, bool nameOnly)
    {
        var item = entry.Item;
        if (nameOnly)
        {
            Empty(writer, Dav, name);
            return;
        }
        if (name == "lockdiscovery")
        {
            Discovery(writer, href, entry.Lock);
            return;
        }
        writer.WriteStartElement("D", name, Dav);
        switch (name)
        {
            case "creationdate": writer.WriteString(item.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)); break;
            case "displayname": writer.WriteString(item.Path.Count == 0 ? ProductInfo.Name : item.Name); break;
            case "getcontentlength": writer.WriteString(item.Size.ToString(CultureInfo.InvariantCulture)); break;
            case "getcontenttype": writer.WriteString(WebDav.TypeOf(item.Name)); break;
            case "getetag": writer.WriteString(item.Tag); break;
            case "getlastmodified": writer.WriteString(item.ModifiedAt.ToString("R", CultureInfo.InvariantCulture)); break;
            case "resourcetype" when item.Folder: writer.WriteElementString("D", "collection", Dav, null); break;
            case "supportedlock" when !item.Folder:
                writer.WriteStartElement("D", "lockentry", Dav);
                Scope(writer);
                writer.WriteEndElement();
                break;
        }
        writer.WriteEndElement();
    }

    private static void Discovery(XmlWriter writer, string href, DriveLock? held)
    {
        writer.WriteStartElement("D", "lockdiscovery", Dav);
        if (held is not null)
        {
            writer.WriteStartElement("D", "activelock", Dav);
            Scope(writer);
            writer.WriteElementString("D", "depth", Dav, "0");
            if (held.Owner is { } owner) Embed(writer, $"<D:owner xmlns:D=\"DAV:\">{owner}</D:owner>");
            writer.WriteElementString("D", "timeout", Dav, string.Create(CultureInfo.InvariantCulture, $"Second-{held.SecondsLeft}"));
            if (held.Token is { } token) // nur dem, der sie hält
            {
                writer.WriteStartElement("D", "locktoken", Dav);
                writer.WriteElementString("D", "href", Dav, token);
                writer.WriteEndElement();
            }
            writer.WriteStartElement("D", "lockroot", Dav);
            writer.WriteElementString("D", "href", Dav, href);
            writer.WriteEndElement();
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
    }

    private static void Scope(XmlWriter writer)
    {
        writer.WriteStartElement("D", "lockscope", Dav);
        writer.WriteElementString("D", "exclusive", Dav, null);
        writer.WriteEndElement();
        writer.WriteStartElement("D", "locktype", Dav);
        writer.WriteElementString("D", "write", Dav, null);
        writer.WriteEndElement();
    }

    private static void WriteDead(XmlWriter writer, DriveProperty property, bool nameOnly)
    {
        if (nameOnly || property.Value is null) Empty(writer, property.Namespace, property.Name);
        else Embed(writer, property.Value);
    }

    /// <summary>Setzt gespeichertes XML neu zusammen, statt es ungeprüft durchzureichen.</summary>
    private static void Embed(XmlWriter writer, string xml) => XElement.Parse(xml, LoadOptions.PreserveWhitespace).WriteTo(writer);

    private static void Empty(XmlWriter writer, string space, string name)
    {
        writer.WriteStartElement(space == Dav ? "D" : space.Length == 0 ? "" : "X", name, space);
        writer.WriteEndElement();
    }

    private static async Task SendAsync(HttpContext context, int status, Action<XmlWriter> write, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await using (var writer = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Async = true, CheckCharacters = false }))
        {
            write(writer);
            await writer.FlushAsync();
        }
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/xml; charset=utf-8";
        context.Response.ContentLength = buffer.Length;
        buffer.Position = 0;
        await buffer.CopyToAsync(context.Response.Body, ct);
    }
}

/// <summary>Kopfzeile <c>If</c> (RFC 4918, 10.4): <c>[&lt;Adresse&gt;] ( [Not] &lt;Sperre&gt; | ["Kennzeichen"] … ) …</c>.</summary>
internal static class DavIf
{
    private const int MaxLength = 8000;

    public static IReadOnlyList<DriveConditionList> Parse(string text, Func<string, IReadOnlyList<string>?> local)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        if (text.Length > MaxLength) throw Bad();
        var lists = new List<DriveConditionList>();
        IReadOnlyList<string>? path = null;
        var foreign = false;
        var at = 0;
        while (Next(text, ref at) is var start and not '\0')
        {
            if (start == '<')
            {
                path = local(Until(text, ref at, '>'));
                foreign = path is null; // was nicht auf diesem Laufwerk liegt, erfüllt nie eine Bedingung
                continue;
            }
            if (start != '(') throw Bad();
            lists.Add(new DriveConditionList(foreign ? null : path, foreign ? [new DriveCondition(false, "", null)] : ReadList(text, ref at)));
            if (foreign) Until(text, ref at, ')');
        }
        return lists.Count == 0 ? throw Bad() : lists;
    }

    private static IReadOnlyList<DriveCondition> ReadList(string text, ref int at)
    {
        var conditions = new List<DriveCondition>();
        var not = false;
        while (true)
        {
            switch (Next(text, ref at))
            {
                case ')' when conditions.Count > 0 && !not: return conditions;
                case '<': conditions.Add(new DriveCondition(not, Until(text, ref at, '>'), null)); not = false; break;
                case '[': conditions.Add(new DriveCondition(not, null, Until(text, ref at, ']'))); not = false; break;
                case 'N' or 'n' when !not && string.Compare(text, at, "ot", 0, 2, StringComparison.OrdinalIgnoreCase) == 0: at += 2; not = true; break;
                default: throw Bad();
            }
        }
    }

    private static char Next(string text, ref int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
        return at < text.Length ? text[at++] : '\0';
    }

    private static string Until(string text, ref int at, char end)
    {
        var stop = text.IndexOf(end, at);
        if (stop < 0) throw Bad();
        var part = text[at..stop];
        at = stop + 1;
        return part;
    }

    private static ApiException Bad() => CommonErrors.BadRequest.With(("name", "If"));
}
