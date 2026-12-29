// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Setzerei.Core;
using Setzerei.Core.Data;

namespace Setzerei.Agent;

/// <summary>Name und Fassung des Programms.</summary>
internal static class AgentInfo
{
    public const string ServiceName = "SetzereiAgent";

    /// <summary>Fassung ohne Bauangaben.</summary>
    public static string Version { get; } = (typeof(AgentInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0").Split('+')[0];

    /// <summary>Datenordner ohne eigene Angabe.</summary>
    public static string DefaultFolder => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ICT-Baden", "Setzerei Agent")
        : "/var/lib/ictbaden/setzerei-agent";
}

/// <summary>Verbindung zum Server, wie sie beim Anmelden entsteht. Der Schlüssel liegt nur verschlüsselt beziehungsweise mit engen Rechten vor.</summary>
internal sealed record AgentConnection
{
    /// <summary>Adresse des Servers ohne Schrägstrich am Ende.</summary>
    public required string Server { get; init; }

    /// <summary>SHA-256 des erwarteten Zertifikats; ohne Angabe prüft das Betriebssystem.</summary>
    public string? Fingerprint { get; init; }

    /// <summary>Der Verwalter hat unverschlüsseltes HTTP ausdrücklich erlaubt.</summary>
    public bool AllowHttp { get; init; }

    /// <summary>Eigener Proxy; ohne Angabe gelten die Einstellungen des Systems und <c>HTTPS_PROXY</c>.</summary>
    public string? Proxy { get; init; }

    /// <summary>Kennung des Computers in der Setzerei.</summary>
    public string ComputerId { get; init; } = "";

    /// <summary>Name des Computers in der Setzerei zur Zeit der Anmeldung.</summary>
    public string Computer { get; init; } = "";

    /// <summary>Geschützter Schlüssel (<see cref="KeyProtection"/>).</summary>
    public string Key { get; init; } = "";

    /// <summary>Prüft Adresse, Fingerabdruck und Proxy und bringt sie in einheitliche Form.</summary>
    public static AgentConnection Create(string server, string? fingerprint, bool allowHttp, string? proxy)
    {
        var text = server.Trim().TrimEnd('/');
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.Host.Length == 0 || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ConfigurationException($"„{server}“ ist keine Adresse eines Servers, z. B. https://setzerei.example.com.");
        if (uri.Scheme == "http" && !uri.IsLoopback && !allowHttp)
            throw new ConfigurationException("Der Server ist nur über HTTPS sicher zu erreichen: Über http:// kann jeder im Netz Schlüssel und Druckdaten mitlesen. Wer das in Kauf nimmt, ergänzt --allow-http.");
        string? pin = null;
        if (fingerprint is not null)
        {
            pin = new string([.. fingerprint.Where(char.IsAsciiHexDigit).Select(char.ToUpperInvariant)]);
            if (pin.Length != 64 || fingerprint.Any(c => !char.IsAsciiHexDigit(c) && c is not (':' or ' ' or '-'))) throw new ConfigurationException("--fingerprint erwartet den SHA-256-Fingerabdruck des Zertifikats: 64 Zeichen 0–9 und A–F.");
            if (uri.Scheme != "https") throw new ConfigurationException("--fingerprint gibt es nur zu einer https-Adresse.");
        }
        if (proxy is not null && (!Uri.TryCreate(proxy, UriKind.Absolute, out var via) || via.Scheme is not ("http" or "https" or "socks5"))) throw new ConfigurationException($"--proxy: „{proxy}“ ist keine Adresse wie http://proxy:3128.");
        return new AgentConnection { Server = text, Fingerprint = pin, AllowHttp = allowHttp, Proxy = proxy };
    }
}

/// <summary>Was der Verwalter des Computers freigibt. Der Server kann das nicht ändern und erfährt nur, was hier steht.</summary>
internal sealed record AgentPolicy
{
    /// <summary>Ports üblicher Druckwege: Rohdaten, Rohdaten über TLS, LPR und die Rohdatenports mancher älterer Geräte.</summary>
    public static readonly IReadOnlyList<int> DefaultPorts = [9100, 9143, 515, 6101];

    /// <summary>Freigegebene Warteschlangen, <c>*</c> steht für beliebige Zeichen. Eine genau genannte gilt auch, wenn sie kein Gerät ist.</summary>
    public IReadOnlyList<string> Printers { get; init; } = ["*"];

    /// <summary>Ausgenommene Warteschlangen.</summary>
    public IReadOnlyList<string> Blocked { get; init; } = [];

    /// <summary>Adressen und Netze, in denen der Agent Drucker ansprechen darf; leer heißt keine.</summary>
    public IReadOnlyList<string> Networks { get; init; } = [];

    /// <summary>Ports, an denen er es darf.</summary>
    public IReadOnlyList<int> Ports { get; init; } = DefaultPorts;

    /// <summary>Kleinste Stufe im Protokoll.</summary>
    public string LogLevel { get; init; } = "information";
}

/// <summary>Schutz des Schlüssels: unter Windows an den Rechner gebunden, überall durch die Rechte des Ordners.</summary>
internal static class KeyProtection
{
    private static readonly byte[] Purpose = "Setzerei Agent"u8.ToArray();

    /// <summary>Verschlüsselt den Schlüssel für die Ablage. Dienstkonto und einrichtender Administrator müssen ihn beide lesen können, darum gilt er für den Rechner.</summary>
    public static string Protect(string key) => OperatingSystem.IsWindows()
        ? "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Purpose, DataProtectionScope.LocalMachine))
        : "file:" + key;

    /// <summary>Liest den Schlüssel; ein Ordner, der von einem anderen Rechner kopiert wurde, hat unter Windows keinen lesbaren.</summary>
    public static string Unprotect(string text)
    {
        if (text.StartsWith("file:", StringComparison.Ordinal)) return text[5..];
        if (text.StartsWith("dpapi:", StringComparison.Ordinal) && OperatingSystem.IsWindows())
        {
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(text[6..]), Purpose, DataProtectionScope.LocalMachine));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                throw new ConfigurationException("Der Schlüssel dieses Computers ist nicht lesbar, etwa weil der Ordner von einem anderen Rechner stammt. Bitte in der Setzerei einen neuen Code erzeugen und den Computer neu verbinden.");
            }
        }
        throw new ConfigurationException("Der Schlüssel dieses Computers ist nicht lesbar. Bitte in der Setzerei einen neuen Code erzeugen und den Computer neu verbinden.");
    }
}

/// <summary>Die Dateien des Agenten im Datenordner: <c>agent.key</c> mit der Verbindung, <c>agent.json</c> mit den Freigaben.</summary>
internal sealed class AgentFiles(DataFolder folder)
{
    public const string ConnectionFile = "agent.key";
    public const string PolicyFile = "agent.json";
    public const string JournalFile = "agent.journal";
    public const string LockFile = "agent.lock";

    private static readonly JsonSerializerOptions Pretty = new(SetzereiJson.Column) { WriteIndented = true };

    /// <summary>Zum Lesen durch Menschen: Kommentare und Kommas am Ende sind erlaubt.</summary>
    private static readonly JsonSerializerOptions Reading = new(SetzereiJson.Column) { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public DataFolder Folder { get; } = folder;

    /// <summary>Verbindung oder <c>null</c>, solange der Computer nicht angemeldet ist.</summary>
    public AgentConnection? Connection() => Read<AgentConnection>(ConnectionFile);

    /// <summary>Freigaben; ohne Datei die Vorgabe.</summary>
    public AgentPolicy Policy()
    {
        var policy = Read<AgentPolicy>(PolicyFile) ?? new AgentPolicy();
        foreach (var network in policy.Networks)
        {
            if (!Core.Security.Networks.IsValid(network)) throw new ConfigurationException($"{PolicyFile}: „{network}“ ist weder Adresse noch Netz, z. B. 192.168.10.0/24.");
        }
        if (policy.Ports.FirstOrDefault(p => p is < 1 or > 65535) is var port and not 0) throw new ConfigurationException($"{PolicyFile}: {port} ist kein Port.");
        return policy;
    }

    /// <summary>Speichert die Verbindung.</summary>
    public void Save(AgentConnection connection) => Write(ConnectionFile, connection);

    /// <summary>Speichert die Freigaben.</summary>
    public void Save(AgentPolicy policy) => Write(PolicyFile, policy);

    /// <summary>Ändert sich, sobald jemand eine der Dateien schreibt; so übernimmt ein laufender Agent Änderungen ohne Neustart.</summary>
    public string Stamp(string file)
    {
        var info = new FileInfo(Folder.Path(file));
        return info.Exists ? $"{info.LastWriteTimeUtc.Ticks}/{info.Length}" : "";
    }

    private T? Read<T>(string file) where T : class
    {
        var path = Folder.Path(file);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Reading) ?? throw new ConfigurationException($"{file} ist leer.") : null;
            }
            catch (JsonException ex)
            {
                throw new ConfigurationException($"{path} ist nicht lesbar: {ex.Message}");
            }
            catch (UnauthorizedAccessException)
            {
                throw new ConfigurationException($"Kein Zugriff auf {path}. Bitte mit den Rechten eines Verwalters aufrufen{(OperatingSystem.IsWindows() ? " (Eingabeaufforderung „Als Administrator ausführen“)" : " (sudo)")}.");
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(50); // wird gerade ersetzt
            }
        }
    }

    private void Write<T>(string file, T value)
    {
        var path = Folder.Path(file);
        DataFolder.WritePrivateFile(path, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Pretty) + "\n"));
        if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess) GiveToOwner(path);
    }

    /// <summary>
    /// Mit sudo geschrieben gehört die Datei root, der Dienst läuft aber unter einem eigenen Konto. Sie bekommt deshalb den Besitzer des
    /// Ordners. Das kann .NET nicht selbst.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private void GiveToOwner(string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("chown") { ArgumentList = { $"--reference={Folder.Root}", "--", path }, RedirectStandardError = true });
            process?.WaitForExit();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // ohne chown läuft hier auch kein eigenes Dienstkonto
        }
    }
}
