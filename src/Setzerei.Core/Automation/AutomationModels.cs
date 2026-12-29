// SPDX-License-Identifier: MIT
using System.Text.Json;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Core.Automation;

/// <summary>Zustand einer Automatik.</summary>
public enum AutomationState
{
    /// <summary>Noch nie aktiviert.</summary>
    Draft,

    /// <summary>Angehalten.</summary>
    Stopped,

    /// <summary>Läuft.</summary>
    Running,

    /// <summary>Soll laufen, kommt aber nicht an ihre Quelle; versucht es weiter.</summary>
    Problem,
}

/// <summary>Zustand einer Ausführung.</summary>
public enum RunState
{
    /// <summary>Wartet, auch auf den nächsten Versuch.</summary>
    Queued,

    /// <summary>Wird gelesen und eingereicht.</summary>
    Running,

    /// <summary>Druckaufträge sind angenommen, der Drucker ist noch nicht fertig.</summary>
    Printing,

    /// <summary>Alles gedruckt.</summary>
    Done,

    /// <summary>Gelesen, aber es war nichts zu drucken.</summary>
    Empty,

    /// <summary>Gleiche Eingabe wie eine frühere; nicht gedruckt.</summary>
    Duplicate,

    /// <summary>Gescheitert.</summary>
    Failed,

    /// <summary>Ob alles gedruckt wurde, muss jemand nachsehen.</summary>
    Unclear,

    /// <summary>Von Hand abgebrochen, bevor etwas gedruckt wurde.</summary>
    Canceled,
}

/// <summary>Zahlen eines Tages.</summary>
/// <param name="Runs">Ausführungen.</param>
/// <param name="Labels">Gedruckte Etiketten.</param>
/// <param name="Failed">Gescheiterte und unklare Ausführungen.</param>
public sealed record AutomationToday(int Runs, long Labels, int Failed);

/// <summary>Automatik in Listen.</summary>
public record AutomationItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public string? Description { get; init; }

    /// <summary>Quelle.</summary>
    public required SourceKind Source { get; init; }

    /// <summary>Quelle in Kurzform, z. B. Ordner und Muster oder Port.</summary>
    public string? SourceText { get; init; }

    /// <summary>Zustand.</summary>
    public required AutomationState State { get; init; }

    /// <summary>Probebetrieb: liest und prüft alles, druckt aber nichts.</summary>
    public required bool Trial { get; init; }

    /// <summary>Der Entwurf weicht vom aktiven Stand ab.</summary>
    public required bool HasChanges { get; init; }

    /// <summary>Nummer des aktiven Stands; 0 = keiner.</summary>
    public required int ActiveNumber { get; init; }

    /// <summary>Aktiviert.</summary>
    public DateTimeOffset? ActivatedAt { get; init; }

    /// <summary>Aktiviert von.</summary>
    public PrincipalRef? ActivatedBy { get; init; }

    /// <summary>Warum die Quelle nicht erreichbar ist.</summary>
    public ErrorInfo? Problem { get; init; }

    /// <summary>Seit wann.</summary>
    public DateTimeOffset? ProblemAt { get; init; }

    /// <summary>Fehler, die noch niemand quittiert hat.</summary>
    public required int Errors { get; init; }

    /// <summary>Wartende und laufende Ausführungen.</summary>
    public required int Waiting { get; init; }

    /// <summary>Heute.</summary>
    public required AutomationToday Today { get; init; }

    /// <summary>Letzte Eingabe.</summary>
    public DateTimeOffset? LastRunAt { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Zuletzt geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Zuletzt geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung für gleichzeitige Änderungen.</summary>
    public required int Version { get; init; }
}

/// <summary>Automatik mit Entwurf und aktivem Stand.</summary>
public sealed record AutomationDetail : AutomationItem
{
    /// <summary>Entwurf.</summary>
    public required AutomationDefinition Definition { get; init; }

    /// <summary>Aktiver Stand.</summary>
    public AutomationDefinition? Active { get; init; }

    /// <summary>Was dem Entwurf zum Aktivieren fehlt, nach Feld.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<FieldError>> Problems { get; init; }

    /// <summary>Kennwort des Postfachs ist hinterlegt.</summary>
    public required bool HasPassword { get; init; }

    /// <summary>Beginn des Schlüssels für den HTTP-Eingang.</summary>
    public string? KeyStart { get; init; }

    /// <summary>Schlüssel erzeugt.</summary>
    public DateTimeOffset? KeyCreatedAt { get; init; }

    /// <summary>Zuletzt mit dem Schlüssel gesendet, auf die Minute.</summary>
    public DateTimeOffset? KeyUsedAt { get; init; }

    /// <summary>Vorheriger Schlüssel, solange er noch gilt.</summary>
    public OldAutomationKey? OldKey { get; init; }

    /// <summary>Name des Beispiels.</summary>
    public string? SampleName { get; init; }

    /// <summary>Konto, mit dem gedruckt wird; <c>null</c>, wenn es fehlt oder gesperrt ist.</summary>
    public string? RunAsName { get; init; }

    /// <summary>Namen zu Kennungen im Entwurf (Vorlagen, Drucker, Verbindungen, Webhooks, Ersetzungen).</summary>
    public required IReadOnlyDictionary<string, string> Names { get; init; }
}

/// <summary>Angaben beim Anlegen und Ändern.</summary>
public sealed record AutomationInput
{
    /// <summary>Name.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Entwurf; ersetzt den bisherigen vollständig.</summary>
    public Optional<AutomationDefinition?> Definition { get; init; }

    /// <summary>Neues Kennwort des Postfachs; <c>null</c> entfernt es.</summary>
    public Optional<string?> Password { get; init; }

    /// <summary>Fassung, auf der die Änderung beruht.</summary>
    public int? Version { get; init; }
}

/// <summary>Neuer Schlüssel des HTTP-Eingangs; nur dieses eine Mal lesbar.</summary>
/// <param name="Key">Schlüssel.</param>
/// <param name="Automation">Automatik.</param>
public sealed record AutomationKey(string Key, AutomationDetail Automation);

/// <summary>Aktivierter Stand.</summary>
/// <param name="Number">Nummer.</param>
/// <param name="CreatedAt">Aktiviert.</param>
/// <param name="CreatedBy">Von wem.</param>
/// <param name="Active">Gilt gerade.</param>
public sealed record AutomationVersion(int Number, DateTimeOffset CreatedAt, PrincipalRef? CreatedBy, bool Active);

/// <summary>Vorheriger Schlüssel des HTTP-Eingangs in der Übergangszeit.</summary>
/// <param name="KeyStart">Seine ersten Zeichen.</param>
/// <param name="Until">So lange gilt er noch.</param>
/// <param name="UsedAt">Zuletzt benutzt; daran ist zu sehen, ob noch jemand umstellen muss.</param>
public sealed record OldAutomationKey(string KeyStart, DateTimeOffset Until, DateTimeOffset? UsedAt);

/// <summary>Neuer Schlüssel des HTTP-Eingangs.</summary>
/// <param name="GraceHours">So viele Stunden gilt der alte noch neben dem neuen (0–720); ohne Angabe gar nicht.</param>
public sealed record InputKeyRenewal(int GraceHours = 0);

/// <summary>Fehler einer Ausführung.</summary>
public sealed record RunError
{
    /// <summary>Fehler.</summary>
    public required ErrorInfo Error { get; init; }

    /// <summary>Einzelheiten nach Feld.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<FieldError>>? Fields { get; init; }

    /// <summary>Aus einer Ausnahme.</summary>
    /// <param name="error">Ausnahme.</param>
    public static RunError Of(ApiException error) => new() { Error = error.ToInfo(), Fields = error.Fields is { Count: > 0 } fields ? fields.Take(20).ToDictionary(f => f.Key, f => f.Value) : null };

    /// <summary>
    /// Derselbe Fehler für jemanden, der die Eingaben nicht sehen darf: Was aus einer Eingabe stammen kann, ist durch „…“ ersetzt. Stehen bleibt nur,
    /// was sicher harmlos ist: Zahlen, Feldnamen, Zustände.
    /// </summary>
    public RunError WithoutValues() => new()
    {
        Error = WithoutValues(Error)!, Fields = Fields?.ToDictionary(f => f.Key, f => (IReadOnlyList<FieldError>)[.. f.Value.Select(e => e with { Args = WithoutValues(e.Args) })]),
    };

    /// <summary>Wie <see cref="WithoutValues()"/> für einen einzelnen Fehler.</summary>
    /// <param name="error">Fehler.</param>
    public static ErrorInfo? WithoutValues(ErrorInfo? error) => error is null ? null : error with { Args = WithoutValues(error.Args) };

    /// <summary>Meldungen zu Feldern für andere Programme: mit dem einen Satz in der Sprache des Servers, ohne die übrigen Sprachen.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<FieldError>>? WithoutLanguages() => Fields?.ToDictionary(f => f.Key, f => (IReadOnlyList<FieldError>)[.. f.Value.Select(e => e.Args?.ContainsKey(LocalizedText.ByLanguage) != true ? e
        : e with { Args = e.Args.Where(a => a.Key != LocalizedText.ByLanguage).ToDictionary(a => a.Key, a => a.Value) })]);

    /// <summary>
    /// Der Fehler in einem Satz, ohne Werte der Eingabe: Statt des Sammelfehlers SET-1003, der nur auf markierte Felder verweist, nennt er die Felder und
    /// was mit ihnen ist („Artikel: Eingabe fehlt“).
    /// </summary>
    public ErrorInfo Summary() => Error.Code != CommonErrors.Invalid.Code ? WithoutValues(Error)!
        : Fields is not { Count: > 0 } ? new ErrorInfo(AutomationErrors.ValuesInvalid.Code, "automation.valuesInvalid")
        : new ErrorInfo(AutomationErrors.ValuesInvalid.Code, AutomationErrors.ValuesInvalid.Key, new Dictionary<string, object?>(Numbers(Error.Args))
        {
            ["reasons"] = Fields.Where(f => f.Value.Count > 0).Take(MaxReasons).Select(f => Named(f.Key, f.Value[0], WithoutValues(f.Value[0].Args, f.Key))).ToList(),
        });

    /// <summary>Der Grund als Einsatz für eine andere Meldung: die erste Meldung zu einem Feld, sonst der Fehler selbst. Mit Werten.</summary>
    public LocalizedText Reason() => Fields?.FirstOrDefault() is { Value: { Count: > 0 } errors } field ? Named(field.Key, errors[0], errors[0].Args) : new LocalizedText(Error.Key, Error.Args);

    private const int MaxReasons = 5;

    /// <summary>Meldung mit dem Feld davor, außer sie nennt es schon selbst.</summary>
    private static LocalizedText Named(string field, FieldError error, IReadOnlyDictionary<string, object?>? args)
    {
        var text = new LocalizedText(error.Key, args);
        return args?.Values.Any(v => TextOf(v)?.Equals(field, StringComparison.OrdinalIgnoreCase) == true) == true ? text
            : new LocalizedText("automation.fieldReason", new Dictionary<string, object?> { ["field"] = field, ["reason"] = text });
    }

    private static string? TextOf(object? value) => value switch { string text => text, JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(), _ => null };

    private static Dictionary<string, object?> Numbers(IReadOnlyDictionary<string, object?>? args) => (args ?? new Dictionary<string, object?>()).Where(a => a.Key is "record" or "step").ToDictionary(a => a.Key, a => a.Value);

    private static readonly HashSet<string> Harmless = new(StringComparer.Ordinal) { "field", "column", "table", "step", "state", "port", "key", "job" };

    /// <param name="args">Werte.</param>
    /// <param name="field">Name des Felds; er gehört zur Vorlage und darf stehen bleiben.</param>
    private static Dictionary<string, object?>? WithoutValues(IReadOnlyDictionary<string, object?>? args, string? field = null) => args?.Where(a => a.Key != LocalizedText.ByLanguage).ToDictionary(a => a.Key, a => a.Value switch
    {
        null or bool or int or long => a.Value,
        LocalizedText text => new LocalizedText(text.Key, WithoutValues(text.Args)),
        JsonElement { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null } => a.Value,
        JsonElement { ValueKind: JsonValueKind.Object } json when json.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String => new LocalizedText(key.GetString()!,
            json.TryGetProperty("args", out var inner) && inner.ValueKind == JsonValueKind.Object ? WithoutValues(inner.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value)) : null),
        _ => Harmless.Contains(a.Key) || (field is not null && TextOf(a.Value) == field) ? a.Value : "…",
    });
}

/// <summary>Ausführung in Listen.</summary>
public record RunItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Automatik.</summary>
    public required NamedRef Automation { get; init; }

    /// <summary>Laufende Nummer in der Automatik.</summary>
    public required long Number { get; init; }

    /// <summary>Zustand.</summary>
    public required RunState State { get; init; }

    /// <summary>Probebetrieb.</summary>
    public required bool Trial { get; init; }

    /// <summary>Name der Eingabe: Datei, Anhang, Schlüssel der Zeile.</summary>
    public string? InputName { get; init; }

    /// <summary>Größe in Bytes.</summary>
    public required long InputSize { get; init; }

    /// <summary>Absender.</summary>
    public string? Sender { get; init; }

    /// <summary>Eingegangen.</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>Begonnen.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>Beendet.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Versuche.</summary>
    public required int Attempts { get; init; }

    /// <summary>Nächster Versuch, solange die Ausführung wartet.</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>Datensätze.</summary>
    public required int Records { get; init; }

    /// <summary>Datensätze ohne Druck.</summary>
    public required int Skipped { get; init; }

    /// <summary>Druckaufträge.</summary>
    public required int Jobs { get; init; }

    /// <summary>Etiketten laut Plan.</summary>
    public required long Labels { get; init; }

    /// <summary>Gedruckte Etiketten.</summary>
    public required long Printed { get; init; }

    /// <summary>Fehler.</summary>
    public RunError? Error { get; init; }

    /// <summary>Frühere Ausführung mit derselben Eingabe.</summary>
    public string? OriginalId { get; init; }

    /// <summary>Von Hand wiederholt aus.</summary>
    public string? RepeatOf { get; init; }

    /// <summary>Wer wiederholt hat.</summary>
    public PrincipalRef? RequestedBy { get; init; }
}

/// <summary>Druckauftrag einer Ausführung.</summary>
public sealed record RunJob
{
    /// <summary>Nummer ab 1.</summary>
    public required int Number { get; init; }

    /// <summary>Druck ab 1, wie er in der Automatik steht.</summary>
    public required int Step { get; init; }

    /// <summary>Erster Datensatz.</summary>
    public required int FirstRecord { get; init; }

    /// <summary><c>planned</c>, <c>submitting</c>, <c>skipped</c>, <c>checked</c> (Probebetrieb) oder der Zustand des Druckauftrags.</summary>
    public required string State { get; init; }

    /// <summary>Vorlage.</summary>
    public required NamedRef Template { get; init; }

    /// <summary>Drucker, sobald er feststeht.</summary>
    public NamedRef? Printer { get; init; }

    /// <summary>Etiketten.</summary>
    public required int Labels { get; init; }

    /// <summary>Druckauftrag.</summary>
    public string? JobId { get; init; }

    /// <summary>Fehler.</summary>
    public RunError? Error { get; init; }

    /// <summary>Werte der ersten Etiketten; nur mit dem Recht, Werte zu sehen.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>>? Values { get; init; }
}

/// <summary>Rückmeldung einer Ausführung.</summary>
/// <param name="Kind"><c>source</c>, <c>file</c>, <c>database</c>, <c>webhook</c> oder <c>log</c>.</param>
/// <param name="State"><c>pending</c>, <c>done</c> oder <c>failed</c>.</param>
/// <param name="Attempts">Versuche.</param>
/// <param name="FinishedAt">Beendet.</param>
/// <param name="Error">Fehler.</param>
public sealed record RunReply(string Kind, string State, int Attempts, DateTimeOffset? FinishedAt, RunError? Error);

/// <summary>Ausführung mit allem, was zu ihr gehört.</summary>
public sealed record RunDetail : RunItem
{
    /// <summary>Betreff.</summary>
    public string? Subject { get; init; }

    /// <summary>Nummer des Stands, mit dem sie lief.</summary>
    public int? Definition { get; init; }

    /// <summary>Konto.</summary>
    public PrincipalRef? RunAs { get; init; }

    /// <summary>Druckaufträge, höchstens 200.</summary>
    public required IReadOnlyList<RunJob> JobList { get; init; }

    /// <summary>Rückmeldungen.</summary>
    public required IReadOnlyList<RunReply> Replies { get; init; }

    /// <summary>Eingabe ist noch gespeichert und darf angesehen werden.</summary>
    public required bool InputAvailable { get; init; }

    /// <summary>Anfang der Eingabe als Text.</summary>
    public string? InputText { get; init; }

    /// <summary>Lässt sich noch einmal verarbeiten.</summary>
    public required bool CanRepeat { get; init; }

    /// <summary>Lässt sich abbrechen.</summary>
    public required bool CanCancel { get; init; }
}
