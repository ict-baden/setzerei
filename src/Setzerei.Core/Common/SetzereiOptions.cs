// SPDX-License-Identifier: MIT
using System.Reflection;
using Setzerei.Core.Data;

namespace Setzerei.Core;

/// <summary>
/// Konfiguration, die vor der Datenbank bekannt sein muss: Datei <c>setzerei.json</c>, Umgebung <c>SETZEREI_…</c>, Befehlszeile
/// (steigender Vorrang). Alles andere steht als Einstellung in der Datenbank (<see cref="Operations.ISettings"/>).
/// </summary>
public sealed record SetzereiOptions
{
    /// <summary>Datenordner (vollständiger Pfad).</summary>
    public required string DataFolder { get; init; }

    /// <summary>Adressen, auf denen der Server hört. Vorgabe ist nur der eigene Rechner.</summary>
    public IReadOnlyList<string> Urls { get; init; } = [DefaultUrl];

    /// <summary>Datenbank.</summary>
    public DatabaseOptions Database { get; init; } = new();

    /// <summary>HTTPS-Zertifikat.</summary>
    public HttpsOptions Https { get; init; } = new();

    /// <summary>
    /// Adressen von Reverse-Proxys, deren <c>X-Forwarded-*</c>-Köpfen der Server glaubt. Ein Netz ist möglich, aber nur, wenn darin keine
    /// Benutzer oder API-Zugänge sitzen: Jeder Rechner darin könnte seine Adresse frei angeben.
    /// </summary>
    public IReadOnlyList<string> TrustedProxies { get; init; } = [];

    /// <summary>So viele Reverse-Proxys stehen hintereinander; nur so viele Stufen von <c>X-Forwarded-For</c> gelten.</summary>
    public int ProxyHops { get; init; } = 1;

    /// <summary>
    /// Weitere Namen, unter denen Browser und API-Zugänge den Server ansprechen (<c>etiketten.example.com</c>, <c>*.example.com</c>). Ohne
    /// Eintrag gelten IP-Adressen, <c>localhost</c>, der Rechnername und die öffentliche Adresse aus den Einstellungen.
    /// </summary>
    public IReadOnlyList<string> AllowedHosts { get; init; } = [];

    /// <summary>Protokoll.</summary>
    public LogOptions Log { get; init; } = new();

    /// <summary>Unbeaufsichtigte Einrichtung.</summary>
    public SetupOptions Setup { get; init; } = new();

    /// <summary><c>/metrics</c> anbieten.</summary>
    public bool Metrics { get; init; } = true;

    /// <summary>Größte Anfrage in MiB (Hochladen von Vorlagen und Bildern).</summary>
    public int MaxRequestMegabytes { get; init; } = 64;

    /// <summary>Demobetrieb: Beispieldaten, simulierte Drucker, eigener Ordner in Temp.</summary>
    public bool Demo { get; init; }

    /// <summary>Hauptschlüssel für Geheimnisse (Base64, 32 Byte); sonst Datei <c>schluessel</c> im Datenordner.</summary>
    public string? MasterKey { get; init; }

    /// <summary>Kosten des Kennwort-Hashs (PBKDF2-SHA512). Nur für Tests kleiner als die Vorgabe.</summary>
    public int PasswordIterations { get; init; } = Security.PasswordHasher.DefaultIterations;

    /// <summary>Vorgabeadresse.</summary>
    public const string DefaultUrl = "http://127.0.0.1:9320";

    /// <summary>Hört nur auf dem eigenen Rechner.</summary>
    public bool LoopbackOnly => Urls.All(u => Uri.TryCreate(u.Replace("*", "0.0.0.0").Replace("+", "0.0.0.0"), UriKind.Absolute, out var uri) && uri.IsLoopback);
}

/// <summary>Angaben zur Datenbank.</summary>
public sealed record DatabaseOptions
{
    /// <summary>Art der Datenbank.</summary>
    public DatabaseKind Kind { get; init; } = DatabaseKind.Sqlite;

    /// <summary>Verbindungszeichenfolge für PostgreSQL (Npgsql). Bei SQLite leer.</summary>
    public string? ConnectionString { get; init; }

    /// <summary>Dateiname der SQLite-Datenbank im Datenordner.</summary>
    public const string SqliteFileName = "setzerei.db";
}

/// <summary>Angaben zum Zertifikat: PFX mit Kennwort oder PEM mit Schlüsseldatei. Relative Pfade gelten ab dem Datenordner.</summary>
public sealed record HttpsOptions
{
    /// <summary>PFX- oder PEM-Datei (bei PEM samt Zwischenzertifikaten).</summary>
    public string? Certificate { get; init; }

    /// <summary>Schlüsseldatei zu einem PEM-Zertifikat; leer, wenn der Schlüssel in derselben Datei steht.</summary>
    public string? Key { get; init; }

    /// <summary>Kennwort der PFX- oder Schlüsseldatei.</summary>
    public string? Password { get; init; }

    /// <summary>Browser anweisen, diesen Rechnernamen ein halbes Jahr lang nur noch verschlüsselt anzusprechen (HSTS).</summary>
    public bool Hsts { get; init; } = true;
}

/// <summary>Angaben zum Protokoll.</summary>
public sealed record LogOptions
{
    /// <summary>Kleinste Stufe: trace, debug, information, warning, error.</summary>
    public string Level { get; init; } = "information";

    /// <summary>Protokolldateien im Datenordner schreiben.</summary>
    public bool File { get; init; } = true;

    /// <summary>Tage, die Protokolldateien bleiben.</summary>
    public int RetainDays { get; init; } = 30;

    /// <summary>Größte Protokolldatei in MiB, danach beginnt eine neue.</summary>
    public int MaxFileMegabytes { get; init; } = 20;

    /// <summary>Warnungen und Fehler zusätzlich ins Windows-Ereignisprotokoll (nur unter Windows).</summary>
    public bool EventLog { get; init; }
}

/// <summary>Einrichtung ohne Browser: legt beim ersten Start das Administratorkonto an.</summary>
public sealed record SetupOptions
{
    /// <summary>Fester Einrichtungscode statt eines zufälligen (Verteilung auf mehrere Knoten).</summary>
    public string? Code { get; init; }

    /// <summary>Benutzername des ersten Administrators.</summary>
    public string? AdminUser { get; init; }

    /// <summary>Kennwort des ersten Administrators; muss bei der ersten Anmeldung geändert werden.</summary>
    public string? AdminPassword { get; init; }

    /// <summary>Datei, in der das Kennwort steht (z. B. ein eingehängtes Geheimnis des Containers).</summary>
    public string? AdminPasswordFile { get; init; }

    /// <summary>Name der Installation.</summary>
    public string? InstanceName { get; init; }
}

/// <summary>Feste Angaben zum Produkt.</summary>
public static class ProductInfo
{
    /// <summary>Produktname.</summary>
    public const string Name = "Setzerei";

    /// <summary>Stand der API; steigt nur bei unverträglichen Änderungen.</summary>
    public const int ApiVersion = 1;

    /// <summary>Version ohne Bauangaben.</summary>
    public static string Version { get; } = Informational().Split('+')[0];

    /// <summary>Commit, aus dem gebaut wurde, falls bekannt.</summary>
    public static string? Commit { get; } = Informational().Split('+') is [_, { Length: > 0 } commit, ..] ? commit[..Math.Min(commit.Length, 12)] : null;

    /// <summary>Version des eingebundenen Plakette-Kerns.</summary>
    public static string PlaketteVersion { get; } =
        typeof(ProductInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "PlaketteVersion")?.Value ?? "";

    /// <summary>Sprachen der Oberfläche.</summary>
    public static IReadOnlyList<string> Languages { get; } = ["en", "de", "es", "fr", "zh-Hans"];

    /// <summary>Passende unterstützte Sprache zu einer Kennung wie <c>de-AT</c> oder <c>zh-CN</c>.</summary>
    public static string? MatchLanguage(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var exact = Languages.FirstOrDefault(l => l.Equals(tag, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        var main = tag.Split('-', '_')[0];
        return Languages.FirstOrDefault(l => l.Split('-')[0].Equals(main, StringComparison.OrdinalIgnoreCase));
    }

    private static string Informational() =>
        typeof(ProductInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
}

/// <summary>Dieser Serverprozess in einem Verbund von Knoten.</summary>
public sealed class NodeInfo(TimeProvider time)
{
    /// <summary>Kennung: Rechnername und Zufallsteil, je Start neu.</summary>
    public string Id { get; } = $"{Environment.MachineName}-{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3))}";

    /// <summary>Startzeit.</summary>
    public DateTimeOffset StartedAt { get; } = time.GetUtcNow();
}
