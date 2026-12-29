// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Core.History;

/// <summary>Welche Personen ein Betrachter mit Namen sieht: sich selbst immer, andere je nach Einstellung.</summary>
/// <param name="All">Alle Personen.</param>
/// <param name="OwnId">Eigene Kennung.</param>
internal sealed record PersonView(bool All, string? OwnId)
{
    /// <summary>Der Server selbst und Programme sind keine Personen.</summary>
    public bool Shows(PrincipalRef? person) => person is null || All || person.Kind is ActorKind.System or ActorKind.ApiClient || (person.Id is not null && person.Id == OwnId);
}

/// <summary>Einschränkung einer Abfrage auf das Sichtbare.</summary>
internal sealed record Visible(string Condition, IReadOnlyDictionary<string, object?> Args);

/// <summary>Regeln des Verlaufs an einer Stelle: wer welchen Eintrag und welche Namen sieht, welche Werte nicht aufgehoben werden.</summary>
internal sealed class HistoryRules(ISettings settings)
{
    private const string Extension = ".plakette";

    public async Task<PersonView> PersonsAsync(IAccess access, CancellationToken ct = default)
    {
        var recording = await settings.GetAsync<HistoryRecordingSettings>(ct);
        return new PersonView(recording.PersonNames == PersonNames.Everyone || (recording.PersonNames == PersonNames.UserManagers && access.Has(Permissions.UsersView)), access.Actor.Id);
    }

    /// <summary>Aufträge: eigene immer, fremde mit <c>history.viewAll</c> in sichtbaren Druckergruppen.</summary>
    public static Visible Jobs(IAccess access, string alias = "j")
    {
        access.Require(Permissions.HistoryViewOwn);
        var args = new Dictionary<string, object?> { ["own"] = access.Actor.Id ?? "" };
        if (!access.Has(Permissions.HistoryViewAll)) return new Visible($"{alias}.person_id = @own", args);
        var (scope, groups) = access.PrinterGroups(PrinterRight.See).Sql($"{alias}.printer_group_id", "groups");
        args["groups"] = groups;
        return new Visible($"({alias}.person_id = @own OR {scope})", args);
    }

    /// <summary>Ereignisse: ohne Drucker alle, mit Drucker nur in sichtbaren Druckergruppen.</summary>
    public static Visible Events(IAccess access, string alias = "e")
    {
        access.Require(Permissions.HistoryViewAlerts);
        var (scope, groups) = access.PrinterGroups(PrinterRight.See).Sql($"{alias}.printer_group_id", "groups");
        return new Visible($"({alias}.printer_id IS NULL OR {scope})", new Dictionary<string, object?> { ["groups"] = groups });
    }

    /// <summary>Empfänger von Hinweisen auf Änderungen: wer die Druckergruppe sieht.</summary>
    public static EventScope Scope(string? printerGroupId) => new() { PrinterGroupId = printerGroupId ?? "" };

    public static JobStateGroup GroupOf(PrintJobState state) => state switch
    {
        PrintJobState.Queued or PrintJobState.Held or PrintJobState.Waiting => JobStateGroup.Open,
        PrintJobState.Sending => JobStateGroup.Running,
        PrintJobState.Sent or PrintJobState.Printed => JobStateGroup.Good,
        PrintJobState.Unclear or PrintJobState.Failed => JobStateGroup.Bad,
        PrintJobState.Canceled => JobStateGroup.Canceled,
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    /// <summary>Der Auftrag ist abgeschlossen; „unklar“ wartet noch auf einen Menschen.</summary>
    public static bool IsFinal(PrintJobState state) => state is PrintJobState.Sent or PrintJobState.Printed or PrintJobState.Failed or PrintJobState.Canceled;

    /// <summary>Das Feld gehört zu denen, die nicht aufgehoben werden.</summary>
    public static bool IsHidden(string field, IReadOnlyCollection<string> patterns)
    {
        foreach (var pattern in patterns)
        {
            var text = pattern.Trim('*');
            var found = (pattern.StartsWith('*'), pattern.EndsWith('*')) switch
            {
                (true, true) => field.Contains(text, StringComparison.OrdinalIgnoreCase),
                (true, false) => field.EndsWith(text, StringComparison.OrdinalIgnoreCase),
                (false, true) => field.StartsWith(text, StringComparison.OrdinalIgnoreCase),
                _ => field.Equals(text, StringComparison.OrdinalIgnoreCase),
            };
            if (found) return true;
        }
        return false;
    }

    /// <summary>Name einer Vorlage, wie ihn Listen und Berichte zeigen: ohne die Endung der Datei.</summary>
    public static string LabelName(string file) => file.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? file[..^Extension.Length] : file;

    /// <summary>Kürzt fremden Text auf die Länge seiner Spalte und entfernt Zeichen, die die Datenbank nicht annimmt.</summary>
    public static string? Cut(string? text, int max)
    {
        if (text is null) return null;
        if (text.Contains('\0')) text = text.Replace("\0", "", StringComparison.Ordinal);
        if (text.Length <= max) return text;
        var end = char.IsHighSurrogate(text[max - 2]) ? max - 2 : max - 1;
        return text[..end] + "…";
    }
}

/// <summary>
/// Werte für Texte, wie sie aus JSON-Spalten kommen. Zusammengesetzte werden vor dem Einsetzen selbst zu Text: <c>{ "key", "args" }</c> ist ein
/// anderer Text, eine Liste eine Aufzählung, <c>{ "time" }</c> ein Zeitpunkt, <c>{ "lines": […] }</c> mehrere Zeilen, von denen leere entfallen.
/// </summary>
internal static class TextArgs
{
    /// <summary>Text zu einem Schlüssel in einer Sprache.</summary>
    public static string Get(ITexts texts, string language, string key, IReadOnlyDictionary<string, object?>? args, TimeZoneInfo? zone = null) =>
        texts.Get(language, key, args?.ToDictionary(a => a.Key, a => Plain(texts, language, a.Value, zone, 0)));

    /// <summary>Ein einzelner Wert als Text; <c>null</c> und leer ergeben „–“.</summary>
    public static string Text(ITexts texts, string language, object? value, TimeZoneInfo? zone = null) =>
        Convert.ToString(Plain(texts, language, value, zone, 0), CultureInfo.GetCultureInfo(language)) is { Length: > 0 } text ? text : "–";

    private static object? Plain(ITexts texts, string language, object? value, TimeZoneInfo? zone, int depth)
    {
        if (value is not (null or string or JsonElement or bool) && !value.GetType().IsPrimitive && value is not decimal) value = JsonSerializer.SerializeToElement(value, SetzereiJson.Column);
        if (value is not JsonElement json) return value;
        switch (json.ValueKind)
        {
            case JsonValueKind.String: return json.GetString();
            case JsonValueKind.Number: return json.TryGetInt64(out var whole) ? whole : json.GetDecimal();
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Null: return null;
            case JsonValueKind.Array when depth < 5: return string.Join(", ", json.EnumerateArray().Select(v => Convert.ToString(Plain(texts, language, v, zone, depth + 1), CultureInfo.InvariantCulture)).Where(v => !string.IsNullOrEmpty(v)));
            case JsonValueKind.Object when depth < 5:
                if (json.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String)
                {
                    var args = json.TryGetProperty("args", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner.EnumerateObject().ToDictionary(a => a.Name, a => Plain(texts, language, a.Value, zone, depth + 1)) : null;
                    return texts.Get(language, key.GetString()!, args);
                }
                if (json.TryGetProperty("time", out var time) && Times.TryParse(time.GetString(), out var at))
                {
                    return TimeZoneInfo.ConvertTime(at, zone ?? TimeZoneInfo.Utc).ToString("g", CultureInfo.GetCultureInfo(language));
                }
                if (json.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
                {
                    return string.Join('\n', lines.EnumerateArray().Select(l => Convert.ToString(Plain(texts, language, l, zone, depth + 1), CultureInfo.InvariantCulture)).Where(l => !string.IsNullOrEmpty(l)));
                }
                break;
        }
        return json.GetRawText();
    }
}
