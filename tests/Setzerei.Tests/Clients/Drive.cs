// SPDX-License-Identifier: MIT
using System.Net;
using System.Text;
using System.Xml.Linq;
using Setzerei.Core;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Clients;

/// <summary>Ein Programm am Netzlaufwerk, angemeldet mit einem eigenen Gerätezugang.</summary>
internal sealed class Drive(TestClient http, string userName, string key)
{
    public static readonly XNamespace D = "DAV:";

    public string Authorization { get; set; } = Basic(userName, key);

    public string UserName => userName;

    public string Key => key;

    public static string Basic(string userName, string key) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{key}"));

    /// <summary>Legt ein Gerät für ein Konto mit diesen Ordnerrechten an.</summary>
    public static async Task<(Drive Drive, IAccess Access)> ConnectAsync(SetzereiFixture server, FolderRight[]? rights = null, string device = "Werkstatt-PC", params (string FolderId, FolderRight[] Rights)[] exceptions)
    {
        var (name, access) = await server.AccountAsync(rights ?? Samples.Editor, [Permissions.ClientConnect], exceptions);
        return (await OfAsync(server, name, access, device), access);
    }

    public static async Task<Drive> OfAsync(SetzereiFixture server, string userName, IAccess access, string device = "Werkstatt-PC")
    {
        var created = await server.Get<DeviceKeyService>().CreateAsync(access, new DeviceKeyInput(device));
        return new Drive(server.Anonymous(), userName, created.Key);
    }

    public Task<Answer> SendAsync(string method, string path, object? body = null, params (string Name, string Value)[] headers)
    {
        HttpContent? content = body switch { byte[] bytes => new ByteArrayContent(bytes), string xml => new StringContent(xml, Encoding.UTF8, "text/xml"), _ => null };
        foreach (var (name, value) in headers.Where(h => h.Name.StartsWith("Content-", StringComparison.Ordinal))) content!.Headers.TryAddWithoutValidation(name, value);
        return http.SendAsync(new HttpMethod(method), "~" + (path.StartsWith("//", StringComparison.Ordinal) ? path[1..] : "/dav" + path), content, [("Authorization", Authorization), .. headers]);
    }

    public Task<Answer> PutAsync(string path, byte[] bytes, params (string, string)[] headers) => SendAsync("PUT", path, bytes, headers);

    public Task<Answer> MoveAsync(string from, string to, bool overwrite = true, params (string, string)[] headers) => SendAsync("MOVE", from, null, [("Destination", $"http://localhost/dav{to}"), ("Overwrite", overwrite ? "T" : "F"), .. headers]);

    public async Task<string> LockAsync(string path, HttpStatusCode status = HttpStatusCode.OK, string owner = "<D:href>Programm</D:href>")
    {
        var answer = await SendAsync("LOCK", path, $"""<?xml version="1.0" encoding="utf-8"?><D:lockinfo xmlns:D="DAV:"><D:lockscope><D:exclusive/></D:lockscope><D:locktype><D:write/></D:locktype><D:owner>{owner}</D:owner></D:lockinfo>""", ("Timeout", "Second-600"), ("Depth", "0")).Ok(status);
        return answer.Headers["Lock-Token"].Trim('<', '>');
    }

    public Task<Answer> UnlockAsync(string path, string token) => SendAsync("UNLOCK", path, null, ("Lock-Token", $"<{token}>"));

    /// <summary>Namen in einem Ordner, wie ein Programm sie sieht.</summary>
    public async Task<IReadOnlyList<string>> NamesAsync(string folder)
    {
        var answer = await SendAsync("PROPFIND", folder, null, ("Depth", "1")).Ok(HttpStatusCode.MultiStatus);
        return [.. Responses(answer).Skip(1).Select(r => Uri.UnescapeDataString(Href(r).TrimEnd('/').Split('/')[^1]))];
    }

    public static IReadOnlyList<XElement> Responses(Answer answer) => [.. XDocument.Parse(answer.Text).Root!.Elements(D + "response")];

    public static string Href(XElement response) => response.Element(D + "href")!.Value;

    /// <summary>Wert einer Eigenschaft oder <c>null</c>, wenn der Server sie nicht nennt.</summary>
    public static XElement? Property(XElement response, XName name) =>
        response.Elements(D + "propstat").Where(p => p.Element(D + "status")!.Value.Contains(" 200 ", StringComparison.Ordinal)).Elements(D + "prop").Elements(name).FirstOrDefault();
}

/// <summary>Kurze Wege für die Tests dieses Moduls.</summary>
internal static class ClientSamples
{
    public static Task ChangeAsync<T>(this SetzereiFixture server, Func<T, T> change) where T : class, new() => server.Db.WriteAsync(tx => server.Get<ISettings>().UpdateAsync(tx, server.System.Actor, change));

    /// <summary>Führt eine geplante Aufgabe jetzt aus.</summary>
    public static Task RunAsync(this SetzereiFixture server, string task) => server.Get<IEnumerable<IScheduledTask>>().Single(t => t.Name == task).RunAsync(default);
}
