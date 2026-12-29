// SPDX-License-Identifier: MIT
using Plakette.Core.Devices.Discovery;
using Plakette.Core.Model;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;

namespace Setzerei.Core.Computers;

/// <summary>
/// Protokoll zwischen Agent und Server: HTTP mit JSON, immer vom Agenten aus. Er fragt in einer offenen Anfrage nach Arbeit und meldet Ergebnisse
/// getrennt davon. Beide Seiten übergehen Felder, die sie nicht kennen; Werte, die eine Seite nicht kennt, lehnt sie einzeln ab.
/// </summary>
internal static class AgentProtocol
{
    /// <summary>Fassung dieses Programms.</summary>
    public const int Version = 1;

    /// <summary>Älteste Fassung, mit der es noch spricht.</summary>
    public const int Oldest = 1;

    /// <summary>Pfad der Endpunkte am Server.</summary>
    public const string Path = "/api/v1/agent";

    /// <summary>So lange hält der Server eine Anfrage nach Arbeit offen, kürzer als die Frist üblicher Proxys.</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(25);

    /// <summary>So lange hält der Agent eine Verbindung zum Drucker bereit, bis der Server das Senden freigibt.</summary>
    public static readonly TimeSpan ReadyTime = TimeSpan.FromSeconds(30);

    /// <summary>Schreibt eine Nachricht.</summary>
    public static string Write<T>(T value) => SetzereiJson.Write(value);
}

/// <summary>Anmeldung mit dem Einmalcode aus der Oberfläche.</summary>
internal sealed record AgentEnroll
{
    public string? Code { get; init; }

    /// <summary>Rechnername.</summary>
    public string? Machine { get; init; }

    /// <summary>Betriebssystem in Worten.</summary>
    public string? System { get; init; }

    /// <summary>Fassung des Agenten.</summary>
    public string? Version { get; init; }

    public int ProtocolMin { get; init; }
    public int ProtocolMax { get; init; }
}

/// <summary>Antwort auf die Anmeldung; der Schlüssel erscheint nur hier.</summary>
/// <param name="ComputerId">Kennung des Computers.</param>
/// <param name="Name">Sein Name in der Setzerei.</param>
/// <param name="Key">Schlüssel für alle weiteren Anfragen.</param>
/// <param name="Protocol">Gemeinsame Fassung des Protokolls.</param>
/// <param name="Environment">Kennzeichen eines Servers, der nicht der Produktion dient, z. B. „Test“; fehlt sonst und bei älteren Servern.</param>
internal sealed record AgentEnrolled(string ComputerId, string Name, string Key, int Protocol, string? Environment = null);

/// <summary>Frage nach Arbeit. <see cref="Orders"/> nennt alles, was der Agent gerade hat und noch nicht bestätigt weiß.</summary>
internal sealed record AgentPoll
{
    /// <summary>Kennung dieses Laufs; je Start neu.</summary>
    public string? Boot { get; init; }

    /// <summary>Zahl der Starts mit diesem Schlüssel. Sie allein löst niemanden ab, auch ein kopierter Computer hat eine höhere.</summary>
    public long Epoch { get; init; }

    /// <summary>
    /// Frühere Läufe aus demselben Datenordner, neueste zuerst. Ist der dem Server bekannte dabei, kann dieser Lauf dessen Neustart sein. Eine
    /// Kopie kennt sie auch; darum fragt der Server vor der Ablösung nach. Fehlt bei älteren Agenten.
    /// </summary>
    public IReadOnlyList<string>? Before { get; init; }

    /// <summary>Steigt mit jeder Anfrage dieses Laufs. Eine kleinere als die letzte ist verspätet und bleibt ohne Wirkung; 0 bei älteren Agenten.</summary>
    public long Number { get; init; }

    /// <summary>Älteste und neueste Fassung des Protokolls, die der Agent spricht.</summary>
    public int ProtocolMin { get; init; }

    public int Protocol { get; init; }
    public string? Version { get; init; }
    public string? Machine { get; init; }
    public string? System { get; init; }
    public IReadOnlyList<AgentKnown>? Orders { get; init; }
}

/// <summary>Auftrag beim Agenten mit seinem Stand (<see cref="AgentStates"/>).</summary>
internal sealed record AgentKnown(string Id, string State);

/// <summary>Stände eines Auftrags beim Agenten.</summary>
internal static class AgentStates
{
    /// <summary>Wird vorbereitet oder ausgeführt; noch kein Byte beim Drucker.</summary>
    public const string Opening = "opening";

    /// <summary>Verbunden, wartet auf die Freigabe des Servers.</summary>
    public const string Ready = "ready";

    /// <summary>Das Senden hat begonnen.</summary>
    public const string Sending = "sending";

    /// <summary>Ganz übertragen beziehungsweise beantwortet.</summary>
    public const string Done = "done";

    /// <summary>Gescheitert, <see cref="AgentResult.Started"/> sagt, ob Daten beim Drucker sein können.</summary>
    public const string Failed = "failed";

    /// <summary>Abgelehnt oder aufgegeben, sicher ohne ein Byte zu senden.</summary>
    public const string Refused = "refused";
}

/// <summary>Arbeit für den Agenten.</summary>
internal sealed record AgentWork
{
    /// <summary>Name des Computers in der Setzerei, für die Anzeige am Computer.</summary>
    public string? Name { get; init; }

    public IReadOnlyList<AgentOrder> Orders { get; init; } = [];

    /// <summary>Der Server möchte die Liste der Drucker neu haben.</summary>
    public bool WantInventory { get; init; }
}

/// <summary>Was der Agent mit einem Auftrag tun soll.</summary>
internal static class AgentActions
{
    /// <summary>Druckdaten holen und verbinden, dann <see cref="AgentStates.Ready"/> melden.</summary>
    public const string Open = "open";

    /// <summary>Jetzt senden.</summary>
    public const string Send = "send";

    /// <summary>Vergessen; gesendet wird nichts.</summary>
    public const string Drop = "drop";

    /// <summary>Eine Frage beantworten: Zustand, Zertifikat, Suche, Puffer.</summary>
    public const string Call = "call";
}

/// <summary>Arten von Aufträgen.</summary>
internal static class AgentKinds
{
    public const string Print = "print";
    public const string Probe = "probe";
    public const string Certificate = "certificate";
    public const string Ask = "ask";
    public const string Discard = "discard";
    public const string Discover = "discover";
}

/// <summary>Ein Auftrag; bei <see cref="AgentActions.Send"/> und <see cref="AgentActions.Drop"/> nur Kennung und Aktion.</summary>
internal sealed record AgentOrder
{
    public string Id { get; init; } = "";
    public string Action { get; init; } = "";
    public string? Kind { get; init; }
    public AgentTarget? Target { get; init; }
    public AgentJob? Job { get; init; }

    /// <summary>Netz und Ports bei <see cref="AgentKinds.Discover"/>.</summary>
    public AgentSearch? Search { get; init; }

    /// <summary>Frist einer Abfrage in Millisekunden.</summary>
    public int TimeoutMs { get; init; }
}

/// <summary>Ziel eines Auftrags. Der Agent prüft es gegen das, was sein Verwalter erlaubt hat.</summary>
internal sealed record AgentTarget
{
    /// <summary>Drucker in der Setzerei; Aufträge für denselben laufen nacheinander.</summary>
    public string PrinterId { get; init; } = "";

    /// <summary><c>network</c>, <c>tls</c>, <c>lpr</c> oder <c>system</c>.</summary>
    public string Connection { get; init; } = "";

    public string Address { get; init; } = "";
    public string? CertificateSha256 { get; init; }
    public string Language { get; init; } = "";
    public string? ProfileId { get; init; }

    public static AgentTarget Of(PrinterTarget target) => new()
    {
        PrinterId = target.Id, Connection = EnumText.Of(target.Connection), Address = target.Address, CertificateSha256 = target.CertificateSha256, Language = EnumText.Of(target.Language), ProfileId = target.ProfileId,
    };

    /// <summary>Ziel für die Übertragungswege; <c>null</c>, wenn dieses Programm den Weg oder die Sprache nicht kennt.</summary>
    public PrinterTarget? ToTarget() =>
        EnumText.TryParse<PrinterConnection>(Connection, out var way) && way is PrinterConnection.Network or PrinterConnection.Tls or PrinterConnection.Lpr or PrinterConnection.System
            && EnumText.TryParse<PrinterLanguage>(Language, out var language)
            ? new PrinterTarget(PrinterId, way, Address, CertificateSha256, null, language, ProfileId)
            : null;
}

/// <summary>Druckauftrag; die Daten holt der Agent getrennt und prüft sie gegen <see cref="Sha256"/>.</summary>
internal sealed record AgentJob
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string User { get; init; } = "";
    public string Language { get; init; } = "";
    public string Sha256 { get; init; } = "";
}

/// <summary>Suche nach Druckern in einem Netz, das am Agenten erlaubt sein muss.</summary>
internal sealed record AgentSearch(string Network, IReadOnlyList<int> Ports, bool UseSnmp, string? SnmpCommunity);

/// <summary>Meldung des Agenten. Er wiederholt sie, bis der Server sie bestätigt.</summary>
internal sealed record AgentReport
{
    public string? Boot { get; init; }
    public long Epoch { get; init; }
    public IReadOnlyList<AgentResult>? Results { get; init; }
    public AgentInventory? Inventory { get; init; }

    /// <summary>Der Agent wird gerade ordentlich beendet; der Server muss nicht erst auf sein Schweigen warten.</summary>
    public bool Stopping { get; init; }
}

/// <summary>Stand oder Ergebnis eines Auftrags.</summary>
internal sealed record AgentResult
{
    public string Id { get; init; } = "";
    public string State { get; init; } = "";
    public ErrorInfo? Error { get; init; }

    /// <summary>Druckdaten können beim Drucker sein.</summary>
    public bool Started { get; init; }

    /// <summary>Bei <see cref="AgentStates.Opening"/> und danach: So viele Bytes der Druckdaten sind hier. Solange es mehr werden, wartet der Server.</summary>
    public long? Loaded { get; init; }

    /// <summary>Wann das Ergebnis feststand.</summary>
    public DateTimeOffset? At { get; init; }

    public AgentProbe? Probe { get; init; }
    public AgentBuffer? Buffer { get; init; }
    public IReadOnlyList<AgentFound>? Found { get; init; }
}

/// <summary>Auskunft über den eigenen Computer. Wer sie einholt, übernimmt nichts und gilt auch nicht als verbunden.</summary>
internal sealed record AgentStatus
{
    /// <summary>Name des Computers in der Setzerei.</summary>
    public string Name { get; init; } = "";

    /// <summary>Ein Agent mit diesem Schlüssel ist verbunden.</summary>
    public bool Connected { get; init; }

    /// <summary>Der verbundene ist nicht der, nach dem gefragt wurde.</summary>
    public bool Elsewhere { get; init; }

    /// <summary>Adresse und Rechnername des verbundenen, wenn es ein anderer ist.</summary>
    public string? Other { get; init; }

    /// <summary>Letztes Lebenszeichen.</summary>
    public DateTimeOffset? SeenAt { get; init; }

    /// <summary>Wann zuletzt ein zweiter Rechner mit demselben Schlüssel abgewiesen wurde.</summary>
    public DateTimeOffset? RefusedAt { get; init; }

    /// <summary>Fassung des Servers.</summary>
    public string? Server { get; init; }

    /// <summary>Kennzeichen eines Servers, der nicht der Produktion dient, z. B. „Test“; fehlt sonst und bei älteren Servern.</summary>
    public string? Environment { get; init; }
}

/// <summary>Bestätigung: Diese Meldungen sind verarbeitet, der Agent darf sie vergessen.</summary>
internal sealed record AgentReceipt(IReadOnlyList<string> Accepted);

/// <summary>Zustand eines Druckers.</summary>
internal sealed record AgentProbe
{
    public string Health { get; init; } = "";
    public IReadOnlyList<string> Reasons { get; init; } = [];
    public string? Detail { get; init; }
    public string? Certificate { get; init; }

    public static AgentProbe Of(ProbeResult result) => new() { Health = EnumText.Of(result.Health), Reasons = result.Reasons, Detail = result.Detail, Certificate = result.Certificate };

    /// <summary>Zustand; Gründe, die dieser Server nicht kennt, fallen weg.</summary>
    public ProbeResult ToResult()
    {
        var health = EnumText.TryParse<PrinterHealth>(Health, out var known) ? known : PrinterHealth.Unknown;
        return new ProbeResult(health, [.. Reasons.Where(r => PrinterReasons.All.Contains(r)).Take(20)], Detail is { Length: > 500 } ? Detail[..500] : Detail) { Certificate = Certificate is { Length: 64 } ? Certificate : null };
    }
}

/// <summary>Puffer eines ZPL-Druckers.</summary>
internal sealed record AgentBuffer
{
    /// <summary>Der Drucker hat geantwortet.</summary>
    public bool Answered { get; init; }

    /// <summary>Alles gedruckt, keine Störung.</summary>
    public bool Done { get; init; }

    /// <summary>Ein halbes Format steht im Drucker.</summary>
    public bool Partial { get; init; }
}

/// <summary>Bei einer Suche gefundenes Gerät.</summary>
internal sealed record AgentFound
{
    public string Address { get; init; } = "";
    public string? Name { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }

    /// <summary>Vorgeschlagene Druckersprache; fehlt, wenn das Gerät nichts über sich verrät.</summary>
    public string? Language { get; init; }

    public string? ProfileId { get; init; }

    /// <summary><c>high</c>, <c>medium</c> oder <c>low</c>.</summary>
    public string? Confidence { get; init; }

    public static AgentFound Of(DiscoveredPrinter printer)
    {
        var suggestion = printer.Suggestion;
        var known = suggestion.ReasonCode is not ("none" or "manufacturerNoLanguage");
        return new AgentFound
        {
            Address = printer.Address, Name = printer.Name, Manufacturer = printer.Manufacturer, Model = printer.Model, Language = known ? EnumText.Of(suggestion.Language) : null,
            ProfileId = known ? suggestion.ProfileId : null, Confidence = known ? suggestion.ConfidenceCode : null,
        };
    }
}

/// <summary>Was der Computer anbietet, soweit sein Verwalter es freigibt.</summary>
internal sealed record AgentInventory
{
    /// <summary>Warum es keine Warteschlangen gibt, in der Sprache des Systems.</summary>
    public string? Problem { get; init; }

    public IReadOnlyList<AgentQueue> Queues { get; init; } = [];

    /// <summary>Warteschlangen, die der Verwalter nicht freigibt; nur ihre Zahl.</summary>
    public int Hidden { get; init; }

    /// <summary>Netze, in denen der Agent Drucker ansprechen darf.</summary>
    public IReadOnlyList<string> Networks { get; init; } = [];

    /// <summary>Ports, an denen er es darf.</summary>
    public IReadOnlyList<int> Ports { get; init; } = [];
}

/// <summary>Warteschlange des Betriebssystems.</summary>
internal sealed record AgentQueue
{
    public string Name { get; init; } = "";
    public bool IsDefault { get; init; }
    public string? Driver { get; init; }
    public string? DriverVersion { get; init; }
    public string? Port { get; init; }
    public string? Model { get; init; }
}
