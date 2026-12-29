// SPDX-License-Identifier: MIT
using System.Text.Json.Serialization;
using Plakette.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Automation;

/// <summary>Woher eine Automatik ihre Eingaben bekommt.</summary>
public enum SourceKind
{
    /// <summary>Dateien in einem Ordner auf dem Server oder einer Freigabe.</summary>
    Folder,

    /// <summary>Aufruf über HTTP mit eigenem Schlüssel.</summary>
    Http,

    /// <summary>Eigener TCP-Port für Geräte und alte Programme.</summary>
    Tcp,

    /// <summary>Neue Zeilen einer Datenbanktabelle.</summary>
    Database,

    /// <summary>Feste Zeiten.</summary>
    Schedule,

    /// <summary>Postfach (IMAP).</summary>
    Mail,
}

/// <summary>Quelle; nur der Teil zu <see cref="Kind"/> gilt, die anderen dürfen für einen späteren Wechsel stehen bleiben.</summary>
public sealed record SourceDefinition
{
    /// <summary>Art.</summary>
    public SourceKind Kind { get; init; } = SourceKind.Folder;

    /// <summary>Ordner.</summary>
    public FolderSource? Folder { get; init; }

    /// <summary>HTTP-Eingang.</summary>
    public HttpSource? Http { get; init; }

    /// <summary>TCP-Eingang.</summary>
    public TcpSource? Tcp { get; init; }

    /// <summary>Datenbank.</summary>
    public DatabaseTableSource? Database { get; init; }

    /// <summary>Zeitplan.</summary>
    public ScheduleSource? Schedule { get; init; }

    /// <summary>Postfach.</summary>
    public MailSource? Mail { get; init; }
}

/// <summary>Reihenfolge, in der wartende Dateien drankommen.</summary>
public enum FileOrder
{
    /// <summary>Älteste zuerst.</summary>
    Time,

    /// <summary>Nach Namen.</summary>
    Name,
}

/// <summary>Was nach dem Verarbeiten mit der Datei geschieht.</summary>
public enum FileAfterwards
{
    /// <summary>In die Ordner für Erledigtes und Fehlerhaftes legen.</summary>
    Move,

    /// <summary>Löschen, wenn alles gelang; Fehlerhaftes kommt trotzdem in den Fehlerordner.</summary>
    Delete,
}

/// <summary>Überwachter Ordner.</summary>
public sealed record FolderSource
{
    /// <summary>Vom Verwalter eingetragener Ordner, unter dem alles liegt.</summary>
    public string Root { get; init; } = "";

    /// <summary>Unterordner darin; leer = der eingetragene Ordner selbst.</summary>
    public string Path { get; init; } = "";

    /// <summary>Dateinamen, mehrere mit <c>;</c> getrennt, z. B. <c>*.csv;*.txt</c>.</summary>
    public string Pattern { get; init; } = "*.*";

    /// <summary>Reihenfolge.</summary>
    public FileOrder Order { get; init; } = FileOrder.Time;

    /// <summary>So lange muss eine Datei unverändert sein, bevor sie als fertig geschrieben gilt.</summary>
    public int SettleSeconds { get; init; } = 2;

    /// <summary>Abstand, in dem nachgesehen wird.</summary>
    public int PollSeconds { get; init; } = 5;

    /// <summary>Verbleib der Datei.</summary>
    public FileAfterwards Afterwards { get; init; } = FileAfterwards.Move;

    /// <summary>Unterordner für Erledigtes.</summary>
    public string DoneFolder { get; init; } = "done";

    /// <summary>Unterordner für Fehlerhaftes; daneben liegt der Grund als Textdatei.</summary>
    public string ErrorFolder { get; init; } = "failed";
}

/// <summary>HTTP-Eingang unter <c>/api/v1/inputs/&lt;Kennung&gt;</c>.</summary>
public sealed record HttpSource
{
    /// <summary>Erlaubte Netze; leer = alle.</summary>
    public IReadOnlyList<string> Networks { get; init; } = [];
}

/// <summary>Woran das Ende einer Nachricht zu erkennen ist.</summary>
public enum MessageEnd
{
    /// <summary>Die Gegenstelle schließt die Verbindung.</summary>
    Close,

    /// <summary>Eine Zeichenfolge.</summary>
    Text,

    /// <summary>Feste Länge in Bytes.</summary>
    Length,

    /// <summary>Eine Pause.</summary>
    Idle,
}

/// <summary>TCP-Eingang.</summary>
public sealed record TcpSource
{
    /// <summary>Port; muss im Bereich liegen, den der Verwalter freigibt.</summary>
    public int Port { get; init; }

    /// <summary>Ende einer Nachricht.</summary>
    public MessageEnd End { get; init; } = MessageEnd.Close;

    /// <summary>Zeichenfolge am Ende, mit Sonderzeichen wie <c>&lt;CR&gt;</c>; gehört nicht zur Nachricht.</summary>
    public string EndText { get; init; } = "<CR><LF>";

    /// <summary>Länge in Bytes.</summary>
    public int Length { get; init; } = 1;

    /// <summary>Pause in Millisekunden.</summary>
    public int IdleMilliseconds { get; init; } = 500;

    /// <summary>Erlaubte Netze; leer = alle.</summary>
    public IReadOnlyList<string> Networks { get; init; } = [];

    /// <summary>Antwort senden.</summary>
    public bool Answer { get; init; } = true;
}

/// <summary>Woran neue Zeilen zu erkennen sind.</summary>
public enum RowSelection
{
    /// <summary>An einem steigenden Wert (laufende Nummer, Zeitstempel). Die Tabelle wird nur gelesen.</summary>
    Key,

    /// <summary>An einem Kennzeichen, das nach dem Druck gesetzt wird.</summary>
    Flag,

    /// <summary>Alle Zeilen; gedruckte werden gelöscht.</summary>
    Delete,
}

/// <summary>Tabelle einer Datenverbindung.</summary>
public sealed record DatabaseTableSource
{
    /// <summary>Datenverbindung.</summary>
    public string ConnectionId { get; init; } = "";

    /// <summary>Tabelle oder Sicht.</summary>
    public string Table { get; init; } = "";

    /// <summary>Erkennung neuer Zeilen.</summary>
    public RowSelection Selection { get; init; } = RowSelection.Key;

    /// <summary>Spalte, die jede Zeile eindeutig bezeichnet; bei <see cref="RowSelection.Key"/> die steigende.</summary>
    public string KeyColumn { get; init; } = "";

    /// <summary>Bei <see cref="RowSelection.Key"/>: vorhandene Zeilen beim ersten Start überspringen.</summary>
    public bool SkipExisting { get; init; } = true;

    /// <summary>Spalte mit dem Kennzeichen.</summary>
    public string FlagColumn { get; init; } = "";

    /// <summary>Kennzeichen neuer Zeilen; leer = Feld ist leer.</summary>
    public string FlagNew { get; init; } = "";

    /// <summary>Kennzeichen nach dem Druck.</summary>
    public string FlagDone { get; init; } = "1";

    /// <summary>Kennzeichen nach einem Fehler.</summary>
    public string FlagFailed { get; init; } = "9";

    /// <summary>Abstand der Abfragen.</summary>
    public int PollSeconds { get; init; } = 10;
}

/// <summary>Art des Zeitplans.</summary>
public enum ScheduleKind
{
    /// <summary>In gleichen Abständen.</summary>
    Interval,

    /// <summary>Zu festen Uhrzeiten, wahlweise nur an bestimmten Wochentagen.</summary>
    Times,
}

/// <summary>Zeitplan. Druckt feste Werte oder, mit <see cref="ConnectionId"/>, alle Zeilen einer Tabelle.</summary>
public sealed record ScheduleSource
{
    /// <summary>Art.</summary>
    public ScheduleKind Kind { get; init; } = ScheduleKind.Times;

    /// <summary>Abstand in Minuten.</summary>
    public int Minutes { get; init; } = 60;

    /// <summary>Uhrzeiten <c>HH:mm</c>.</summary>
    public IReadOnlyList<string> Times { get; init; } = [];

    /// <summary>Wochentage; leer = alle.</summary>
    public IReadOnlyList<DayOfWeek> Days { get; init; } = [];

    /// <summary>Versäumtes nach einem Ausfall einmal nachholen; sonst geht es erst beim nächsten Termin weiter.</summary>
    public bool CatchUp { get; init; }

    /// <summary>Datenverbindung für die Datensätze.</summary>
    public string? ConnectionId { get; init; }

    /// <summary>Tabelle oder Sicht.</summary>
    public string? Table { get; init; }
}

/// <summary>Was aus einer Mail gelesen wird.</summary>
public enum MailContent
{
    /// <summary>Anhänge; jeder ist eine eigene Eingabe.</summary>
    Attachments,

    /// <summary>Der Text.</summary>
    Body,
}

/// <summary>Was nach dem Verarbeiten mit der Mail geschieht.</summary>
public enum MailAfterwards
{
    /// <summary>Als gelesen markieren.</summary>
    Seen,

    /// <summary>In einen anderen Ordner verschieben.</summary>
    Move,

    /// <summary>Löschen.</summary>
    Delete,
}

/// <summary>Postfach. Das Kennwort steht nicht hier, sondern verschlüsselt neben der Automatik.</summary>
public sealed record MailSource
{
    /// <summary>Server.</summary>
    public string Host { get; init; } = "";

    /// <summary>Port.</summary>
    public int Port { get; init; } = 993;

    /// <summary>Verschlüsselung.</summary>
    public MailSecurity Security { get; init; } = MailSecurity.Tls;

    /// <summary>Benutzername.</summary>
    public string UserName { get; init; } = "";

    /// <summary>Ordner im Postfach.</summary>
    public string Folder { get; init; } = "INBOX";

    /// <summary>Erlaubte Absender: Adressen oder <c>@domäne</c>. Mails anderer Absender bleiben liegen.</summary>
    public IReadOnlyList<string> Senders { get; init; } = [];

    /// <summary>Text, der im Betreff vorkommen muss.</summary>
    public string? Subject { get; init; }

    /// <summary>Anhang oder Text.</summary>
    public MailContent Content { get; init; } = MailContent.Attachments;

    /// <summary>Namen der Anhänge.</summary>
    public string Pattern { get; init; } = "*.*";

    /// <summary>Verbleib der Mail.</summary>
    public MailAfterwards Afterwards { get; init; } = MailAfterwards.Seen;

    /// <summary>Ordner für erledigte Mails.</summary>
    public string? MoveTo { get; init; }

    /// <summary>Abstand der Abfragen.</summary>
    public int PollSeconds { get; init; } = 60;
}

/// <summary>Aufbau der Eingabe.</summary>
public enum InputFormat
{
    /// <summary>Tabelle mit Trennzeichen (CSV).</summary>
    Csv,

    /// <summary>Feste Breite.</summary>
    Fixed,

    /// <summary>JSON.</summary>
    Json,

    /// <summary>XML.</summary>
    Xml,

    /// <summary>Freier Text; Felder nach Stelle, Suchtext oder Muster.</summary>
    Text,

    /// <summary>Fertige Druckbefehle eines anderen Systems (ZPL, EPL, TSPL …): Die Texte und Codes darin sind die Felder.</summary>
    PrintData,

    /// <summary>Auftragsdatei, die Vorlage, Drucker und Mengen selbst nennt.</summary>
    Jobs,

    /// <summary>Name und Wert, wie aus einem Webformular oder der Adresse.</summary>
    Form,

    /// <summary>Kein Inhalt; ein Datensatz ohne Felder.</summary>
    None,
}

/// <summary>Wie die Eingabe zu lesen ist.</summary>
public sealed record FormatDefinition
{
    /// <summary>Aufbau.</summary>
    public InputFormat Kind { get; init; } = InputFormat.Csv;

    /// <summary>Zeichensatz.</summary>
    public FileEncoding Encoding { get; init; } = FileEncoding.Auto;

    /// <summary>CSV: Trennzeichen; <c>\t</c> ist der Tabulator.</summary>
    public string Delimiter { get; init; } = ";";

    /// <summary>CSV: Anführungszeichen.</summary>
    public string Qualifier { get; init; } = "\"";

    /// <summary>CSV: Die erste Zeile nennt die Spalten.</summary>
    public bool HeaderRow { get; init; } = true;

    /// <summary>CSV, feste Breite: erste Zeile, die zählt.</summary>
    public int StartRow { get; init; } = 1;

    /// <summary>CSV ohne Kopfzeile: Namen der Spalten; feste Breite: Spalten.</summary>
    public IReadOnlyList<ColumnDefinition> Columns { get; init; } = [];

    /// <summary>JSON, XML: Liste, deren Einträge die Datensätze sind, z. B. <c>order.items</c>; leer = der ganze Inhalt ist einer.</summary>
    public string? RecordPath { get; init; }

    /// <summary>Text: Aufteilung in Datensätze.</summary>
    public TextSplit Split { get; init; } = TextSplit.Whole;

    /// <summary>Text: Trennzeichen oder Beginn eines Datensatzes.</summary>
    public string? SplitText { get; init; }

    /// <summary>Text: Felder.</summary>
    public IReadOnlyList<TextField> Fields { get; init; } = [];

    /// <summary>Wie Mengen, Kopien und Zahlen in Bedingungen geschrieben sind.</summary>
    public NumberStyle Numbers { get; init; } = NumberStyle.Auto;
}

/// <summary>Trennzeichen in Zahlen.</summary>
public enum NumberStyle
{
    /// <summary>Ergibt sich aus der Zahl; was zweierlei heißen kann, z. B. <c>1.000</c>, wird abgelehnt.</summary>
    Auto,

    /// <summary>Komma vor den Nachkommastellen, Punkt zwischen Tausendern: <c>1.234,5</c>.</summary>
    Comma,

    /// <summary>Punkt vor den Nachkommastellen, Komma zwischen Tausendern: <c>1,234.5</c>.</summary>
    Point,
}

/// <summary>Spalte.</summary>
/// <param name="Name">Name.</param>
/// <param name="From">Erste Stelle ab 1 (feste Breite).</param>
/// <param name="Length">Breite in Zeichen (feste Breite).</param>
public sealed record ColumnDefinition(string Name, int From = 1, int Length = 0);

/// <summary>Aufteilung von freiem Text.</summary>
public enum TextSplit
{
    /// <summary>Der ganze Text ist ein Datensatz.</summary>
    Whole,

    /// <summary>Jede nicht leere Zeile.</summary>
    Lines,

    /// <summary>Ein Trennzeichen steht zwischen den Datensätzen.</summary>
    Separator,

    /// <summary>Ein Datensatz beginnt mit einer Zeile, die so anfängt.</summary>
    StartsWith,
}

/// <summary>Wie ein Feld in freiem Text zu finden ist.</summary>
public enum TextFind
{
    /// <summary>Zeile, Stelle, Länge.</summary>
    Position,

    /// <summary>Zwischen zwei Texten.</summary>
    Between,

    /// <summary>Regulärer Ausdruck; die erste Klammer, sonst der ganze Treffer.</summary>
    Pattern,
}

/// <summary>Feld in freiem Text.</summary>
public sealed record TextField
{
    /// <summary>Name.</summary>
    public string Name { get; init; } = "";

    /// <summary>Suche.</summary>
    public TextFind Find { get; init; } = TextFind.Between;

    /// <summary>Zeile ab 1.</summary>
    public int Line { get; init; } = 1;

    /// <summary>Erste Stelle ab 1.</summary>
    public int From { get; init; } = 1;

    /// <summary>Länge; 0 = bis zum Ende der Zeile.</summary>
    public int Length { get; init; }

    /// <summary>Text davor.</summary>
    public string? After { get; init; }

    /// <summary>Text dahinter; leer = bis zum Ende der Zeile.</summary>
    public string? Before { get; init; }

    /// <summary>Regulärer Ausdruck.</summary>
    public string? Pattern { get; init; }

    /// <summary>Fehlt das Feld, ist der Datensatz fehlerhaft; sonst bleibt es leer.</summary>
    public bool Required { get; init; } = true;
}

/// <summary>Wie ein Wert entsteht.</summary>
public enum ValueKind
{
    /// <summary>Feld der Eingabe.</summary>
    Field,

    /// <summary>Fester Text, auch mit Feldern in geschweiften Klammern und Sonderzeichen wie <c>&lt;TAB&gt;</c>.</summary>
    Text,

    /// <summary>Formel.</summary>
    Formula,
}

/// <summary>Groß- und Kleinschreibung.</summary>
public enum LetterCase
{
    /// <summary>Wie sie ist.</summary>
    Keep,

    /// <summary>Alles groß.</summary>
    Upper,

    /// <summary>Alles klein.</summary>
    Lower,
}

/// <summary>
/// Regel für einen Wert. Reihenfolge: ermitteln, Ränder entfernen, Steuerzeichen entfernen, ersetzen, Groß-/Kleinschreibung, kürzen; ist danach nichts
/// übrig, gilt <see cref="WhenEmpty"/>.
/// </summary>
public sealed record ValueRule
{
    /// <summary>Art.</summary>
    public ValueKind Kind { get; init; } = ValueKind.Text;

    /// <summary>Feldname, Text oder Formel.</summary>
    public string Source { get; init; } = "";

    /// <summary>Leerzeichen am Rand entfernen.</summary>
    public bool Trim { get; init; } = true;

    /// <summary>Steuerzeichen entfernen.</summary>
    public bool DropControl { get; init; }

    /// <summary>Ersetzungstabelle (Kennung oder Name).</summary>
    public string? Replacements { get; init; }

    /// <summary>Groß- und Kleinschreibung.</summary>
    public LetterCase Case { get; init; }

    /// <summary>Höchstens so viele Zeichen.</summary>
    public int? MaxLength { get; init; }

    /// <summary>Wert, wenn nichts da ist.</summary>
    public string? WhenEmpty { get; init; }

    /// <summary>Fester Text ohne Platzhalter.</summary>
    /// <param name="text">Text.</param>
    public static ValueRule Of(string text) => new() { Source = text.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal) };

    /// <summary>Feld der Eingabe.</summary>
    /// <param name="name">Name.</param>
    public static ValueRule From(string name) => new() { Kind = ValueKind.Field, Source = name };

    /// <summary>Formel.</summary>
    /// <param name="formula">Formel.</param>
    public static ValueRule Compute(string formula) => new() { Kind = ValueKind.Formula, Source = formula };
}

/// <summary>Vergleich in einer Bedingung.</summary>
public enum ConditionOperator
{
    /// <summary>Gleich, ohne Rücksicht auf Groß-/Kleinschreibung.</summary>
    Equals,

    /// <summary>Ungleich.</summary>
    NotEquals,

    /// <summary>Einer der Werte, mit <c>;</c> getrennt.</summary>
    OneOf,

    /// <summary>Enthält.</summary>
    Contains,

    /// <summary>Beginnt mit.</summary>
    StartsWith,

    /// <summary>Endet mit.</summary>
    EndsWith,

    /// <summary>Größer (Zahl, sonst Text).</summary>
    Greater,

    /// <summary>Kleiner (Zahl, sonst Text).</summary>
    Less,

    /// <summary>Leer.</summary>
    Empty,

    /// <summary>Nicht leer.</summary>
    NotEmpty,
}

/// <summary>Bedingung an ein Feld.</summary>
/// <param name="Field">Feld.</param>
/// <param name="Operator">Vergleich.</param>
/// <param name="Value">Vergleichswert.</param>
public sealed record FieldCondition(string Field, ConditionOperator Operator = ConditionOperator.Equals, string Value = "");

/// <summary>Ein Druck: welche Etiketten unter welcher Bedingung.</summary>
public sealed record PrintStep
{
    /// <summary>Name; nur zur Anzeige.</summary>
    public string? Name { get; init; }

    /// <summary>Bedingungen; ohne gilt der Schritt immer.</summary>
    public IReadOnlyList<FieldCondition> Conditions { get; init; } = [];

    /// <summary>Eine erfüllte Bedingung genügt.</summary>
    public bool AnyCondition { get; init; }

    /// <summary>Vorlage: Kennung oder Pfad in der Ablage.</summary>
    public ValueRule Template { get; init; } = new();

    /// <summary>Drucker: Kennung oder Name; ohne Angabe der in der Vorlage hinterlegte.</summary>
    public ValueRule? Printer { get; init; }

    /// <summary>Etiketten je Datensatz; ohne Angabe 1. Bei 0 entsteht keins.</summary>
    public ValueRule? Quantity { get; init; }

    /// <summary>Kopien je Etikett; ohne Angabe 1.</summary>
    public ValueRule? Copies { get; init; }

    /// <summary>Name des Auftrags; ohne Angabe Automatik und Eingabe.</summary>
    public ValueRule? JobName { get; init; }

    /// <summary>Felder des Etiketts.</summary>
    public IReadOnlyDictionary<string, ValueRule> Values { get; init; } = new Dictionary<string, ValueRule>();

    /// <summary>Felder ohne eigene Regel bekommen den gleichnamigen Wert der Eingabe.</summary>
    public bool MatchNames { get; init; } = true;

    /// <summary>Zu lange Werte kürzen statt abzulehnen.</summary>
    public bool CutValues { get; init; }

    /// <summary>Datensätze mit gleicher Vorlage und gleichem Drucker als einen Auftrag drucken.</summary>
    public bool Combine { get; init; } = true;
}

/// <summary>Wann geantwortet wird.</summary>
public enum AnswerTime
{
    /// <summary>Sobald die Druckaufträge angenommen sind.</summary>
    Accepted,

    /// <summary>Wenn der Drucker fertig ist.</summary>
    Printed,
}

/// <summary>Bei welchem Ausgang eine Rückmeldung gilt.</summary>
public enum ReplyOn
{
    /// <summary>Immer.</summary>
    Always,

    /// <summary>Nur, wenn alles gelang.</summary>
    Success,

    /// <summary>Nur bei einem Fehler.</summary>
    Failure,
}

/// <summary>Rückmeldungen an das andere System.</summary>
public sealed record ReplyDefinition
{
    /// <summary>Zeitpunkt der direkten Antwort (HTTP, TCP). Alle anderen Rückmeldungen kommen, wenn das Ergebnis feststeht.</summary>
    public AnswerTime Answer { get; init; } = AnswerTime.Accepted;

    /// <summary>So lange wartet die direkte Antwort höchstens.</summary>
    public int TimeoutSeconds { get; init; } = 30;

    /// <summary>Eigener Text der direkten Antwort; ohne Angabe JSON.</summary>
    public AnswerText? Text { get; init; }

    /// <summary>Datei schreiben.</summary>
    public FileReply? File { get; init; }

    /// <summary>In eine Datenbank schreiben.</summary>
    public DatabaseReply? Database { get; init; }

    /// <summary>Webhook aufrufen.</summary>
    public WebhookReply? Webhook { get; init; }

    /// <summary>Eigener Eintrag im Verlauf.</summary>
    public LogReply? Log { get; init; }
}

/// <summary>Text der direkten Antwort, mit Feldern in geschweiften Klammern.</summary>
/// <param name="Success">Bei Erfolg.</param>
/// <param name="Failure">Bei einem Fehler.</param>
public sealed record AnswerText(string Success, string Failure);

/// <summary>Rückmeldung als Datei.</summary>
public sealed record FileReply
{
    /// <summary>Anlass.</summary>
    public ReplyOn On { get; init; }

    /// <summary>Vom Verwalter eingetragener Ordner.</summary>
    public string Root { get; init; } = "";

    /// <summary>Unterordner.</summary>
    public string Path { get; init; } = "";

    /// <summary>Dateiname, mit Feldern.</summary>
    public string Name { get; init; } = "{$run}.json";

    /// <summary>Inhalt, mit Feldern; leer = JSON wie beim Webhook.</summary>
    public string? Content { get; init; }
}

/// <summary>Rückmeldung in eine Datenbank.</summary>
public sealed record DatabaseReply
{
    /// <summary>Anlass.</summary>
    public ReplyOn On { get; init; }

    /// <summary>Datenverbindung; der Verwalter muss das Schreiben erlaubt haben.</summary>
    public string ConnectionId { get; init; } = "";

    /// <summary>Tabelle.</summary>
    public string Table { get; init; } = "";

    /// <summary>Spalte, an der die zu ändernde Zeile zu erkennen ist; leer = neue Zeile einfügen.</summary>
    public string? KeyColumn { get; init; }

    /// <summary>Wert dazu, mit Feldern.</summary>
    public string? KeyValue { get; init; }

    /// <summary>Spalten und ihre Werte, mit Feldern.</summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();
}

/// <summary>Rückmeldung an ein eingetragenes Ziel.</summary>
public sealed record WebhookReply
{
    /// <summary>Anlass.</summary>
    public ReplyOn On { get; init; }

    /// <summary>Ziel.</summary>
    public string WebhookId { get; init; } = "";
}

/// <summary>Eigener Eintrag im Verlauf.</summary>
public sealed record LogReply
{
    /// <summary>Anlass.</summary>
    public ReplyOn On { get; init; }

    /// <summary>Kurztext, mit Feldern.</summary>
    public string Text { get; init; } = "";

    /// <summary>Langtext, mit Feldern.</summary>
    public string? Details { get; init; }
}

/// <summary>Umgang mit einer Eingabe, die mit gleichem Inhalt noch einmal kommt.</summary>
public enum RepeatHandling
{
    /// <summary>Nicht noch einmal drucken.</summary>
    Skip,

    /// <summary>Wieder drucken.</summary>
    Print,
}

/// <summary>Konto, mit dessen Rechten eine Automatik druckt.</summary>
/// <param name="Kind"><c>user</c> oder <c>apiClient</c>.</param>
/// <param name="Id">Kennung.</param>
public sealed record RunAsAccount(PrincipalKind Kind, string Id);

/// <summary>Alles, was eine Automatik ausmacht: Quelle, Aufbau, Druck, Rückmeldung.</summary>
public sealed record AutomationDefinition
{
    /// <summary>Quelle.</summary>
    public SourceDefinition Source { get; init; } = new();

    /// <summary>Aufbau der Eingabe.</summary>
    public FormatDefinition Format { get; init; } = new();

    /// <summary>Drucke in ihrer Reihenfolge.</summary>
    public IReadOnlyList<PrintStep> Steps { get; init; } = [];

    /// <summary>Je Datensatz alle passenden Drucke ausführen, nicht nur den ersten.</summary>
    public bool AllSteps { get; init; }

    /// <summary>Datensätze, zu denen kein Druck passt, überspringen; sonst sind sie ein Fehler.</summary>
    public bool SkipUnmatched { get; init; }

    /// <summary>Gleiche Eingabe noch einmal.</summary>
    public RepeatHandling Repeats { get; init; } = RepeatHandling.Skip;

    /// <summary>So lange gilt eine Eingabe als Wiederholung.</summary>
    public int RepeatHours { get; init; } = 24;

    /// <summary>Versuche, solange noch nichts gedruckt ist (Drucker, Datenbank oder Ablage vorübergehend nicht erreichbar).</summary>
    public int Attempts { get; init; } = 5;

    /// <summary>Rückmeldung.</summary>
    public ReplyDefinition Reply { get; init; } = new();

    /// <summary>Konto.</summary>
    public RunAsAccount? RunAs { get; init; }

    /// <summary>Hat eine direkte Antwort.</summary>
    [JsonIgnore]
    public bool Answers => Source.Kind is SourceKind.Http || Source is { Kind: SourceKind.Tcp, Tcp.Answer: true };
}
