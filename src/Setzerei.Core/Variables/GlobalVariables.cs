// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Plakette.Core.Data;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Variables;

/// <summary>Globale Variable mit Regeln und jetzigem Stand.</summary>
public sealed record VariableItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name, unter dem Vorlagen sie ansprechen.</summary>
    public required string Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public string? Description { get; init; }

    /// <summary>Wert oder Zähler.</summary>
    public required GlobalVariableKind Kind { get; init; }

    /// <summary>Jetziger Wert; bei Zählern der des nächsten Etiketts.</summary>
    public required string Value { get; init; }

    /// <summary>So steht der Wert auf dem nächsten Etikett (aufgefüllt, mit Vor- und Nachsatz); <c>null</c>, wenn der Zähler erschöpft ist.</summary>
    public string? Output { get; init; }

    /// <summary>Vorsatz.</summary>
    public string? Prefix { get; init; }

    /// <summary>Nachsatz.</summary>
    public string? Suffix { get; init; }

    /// <summary>Kleinster Wert.</summary>
    public string? Minimum { get; init; }

    /// <summary>Größter Wert.</summary>
    public string? Maximum { get; init; }

    /// <summary>Erlaubte Zeichen; bei Zählern über einen Zeichenvorrat auch die Zählfolge.</summary>
    public required AllowedCharacters Allowed { get; init; }

    /// <summary>Eigener Zeichenvorrat.</summary>
    public string? CustomCharacters { get; init; }

    /// <summary>Auffüllen.</summary>
    public required PaddingMode Padding { get; init; }

    /// <summary>Füllzeichen.</summary>
    public required string PadCharacter { get; init; }

    /// <summary>Genau so viele Zeichen wie <see cref="Length"/>.</summary>
    public required bool FixedLength { get; init; }

    /// <summary>Länge.</summary>
    public int? Length { get; init; }

    /// <summary>Zählweise.</summary>
    public required CounterMode Mode { get; init; }

    /// <summary>Schritt; negativ zählt abwärts.</summary>
    public required long Step { get; init; }

    /// <summary>So viele Etiketten bekommen denselben Wert.</summary>
    public required int RepeatEach { get; init; }

    /// <summary>So viele Etiketten hatten den jetzigen Wert schon.</summary>
    public required int RepeatState { get; init; }

    /// <summary>An der Grenze von vorn beginnen.</summary>
    public required bool RolloverAtLimits { get; init; }

    /// <summary>Startwert nach einem Neubeginn.</summary>
    public string? ResetValue { get; init; }

    /// <summary>Neubeginn mit Datum oder Uhrzeit.</summary>
    public DateResetInput? DateReset { get; init; }

    /// <summary>Letzte Vergabe.</summary>
    public DateTimeOffset? LastTime { get; init; }

    /// <summary>Alle Nummern sind vergeben.</summary>
    public required bool Exhausted { get; init; }

    /// <summary>So viele Nummern sind noch frei; <c>null</c> = unbegrenzt.</summary>
    public long? Remaining { get; init; }

    /// <summary>Letzte Änderung des Werts.</summary>
    public required DateTimeOffset ValueChangedAt { get; init; }

    /// <summary>Wer den Wert zuletzt geändert hat.</summary>
    public PrincipalRef? ValueChangedBy { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Regeln zuletzt geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Regeln zuletzt geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung der Regeln; Weiterzählen ändert sie nicht.</summary>
    public required int Version { get; init; }
}

/// <summary>Neubeginn eines Zählers mit Datum oder Uhrzeit.</summary>
public sealed record DateResetInput
{
    /// <summary>Anlass.</summary>
    public CounterResetKind Kind { get; init; } = CounterResetKind.Date;

    /// <summary>Tag des Monats (1–31) oder Wochentag (1 = Montag).</summary>
    public int? Day { get; init; }

    /// <summary>Uhrzeit <c>HH:mm</c>.</summary>
    public string? Time { get; init; }
}

/// <summary>Angaben beim Anlegen und Ändern einer globalen Variablen.</summary>
public sealed record VariableInput
{
    /// <summary>Name.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Wert oder Zähler.</summary>
    public Optional<GlobalVariableKind> Kind { get; init; }

    /// <summary>Anfangswert; nur beim Anlegen, danach über <c>/variables/{id}/value</c>.</summary>
    public Optional<string?> Value { get; init; }

    /// <summary>Vorsatz.</summary>
    public Optional<string?> Prefix { get; init; }

    /// <summary>Nachsatz.</summary>
    public Optional<string?> Suffix { get; init; }

    /// <summary>Kleinster Wert.</summary>
    public Optional<string?> Minimum { get; init; }

    /// <summary>Größter Wert.</summary>
    public Optional<string?> Maximum { get; init; }

    /// <summary>Erlaubte Zeichen.</summary>
    public Optional<AllowedCharacters> Allowed { get; init; }

    /// <summary>Eigener Zeichenvorrat.</summary>
    public Optional<string?> CustomCharacters { get; init; }

    /// <summary>Auffüllen.</summary>
    public Optional<PaddingMode> Padding { get; init; }

    /// <summary>Füllzeichen.</summary>
    public Optional<string?> PadCharacter { get; init; }

    /// <summary>Feste Länge.</summary>
    public Optional<bool> FixedLength { get; init; }

    /// <summary>Länge.</summary>
    public Optional<int?> Length { get; init; }

    /// <summary>Zählweise.</summary>
    public Optional<CounterMode> Mode { get; init; }

    /// <summary>Schritt.</summary>
    public Optional<long> Step { get; init; }

    /// <summary>Wiederholung je Wert.</summary>
    public Optional<int> RepeatEach { get; init; }

    /// <summary>An der Grenze von vorn beginnen.</summary>
    public Optional<bool> RolloverAtLimits { get; init; }

    /// <summary>Startwert nach einem Neubeginn.</summary>
    public Optional<string?> ResetValue { get; init; }

    /// <summary>Neubeginn mit Datum oder Uhrzeit.</summary>
    public Optional<DateResetInput?> DateReset { get; init; }

    /// <summary>Fassung, auf der die Änderung beruht.</summary>
    public int? Version { get; init; }
}

/// <summary>Neuer Wert.</summary>
/// <param name="Value">Wert.</param>
/// <param name="Expected">Wert, den der Aufrufer für den jetzigen hält; weicht er ab, bleibt alles, wie es ist.</param>
public sealed record VariableValue(string? Value, string? Expected = null);

/// <summary>Eintrag im Verlauf der Werte.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="ChangedAt">Zeitpunkt.</param>
/// <param name="ChangedBy">Wer.</param>
/// <param name="Change"><c>created</c>, <c>set</c>, <c>reserved</c> (Druckauftrag), <c>drawn</c> (über die API gezogen), <c>rules</c>, <c>imported</c>.</param>
/// <param name="OldValue">Wert davor.</param>
/// <param name="NewValue">Wert danach.</param>
/// <param name="Amount">Anzahl gezogener Nummern, falls bekannt.</param>
public sealed record VariableChange(string Id, DateTimeOffset ChangedAt, PrincipalRef? ChangedBy, string Change, string? OldValue, string NewValue, int? Amount);

/// <summary>Nummern ziehen.</summary>
public sealed record DrawRequest
{
    /// <summary>Namen oder Kennungen der Variablen; alle werden in einem Schritt weitergezählt.</summary>
    public IReadOnlyList<string>? Variables { get; init; }

    /// <summary>Anzahl der Etiketten.</summary>
    public int Count { get; init; } = 1;

    /// <summary>Die fertigen Werte je Etikett mitliefern (höchstens <see cref="GlobalVariableService.MaxDrawnValues"/>).</summary>
    public bool Values { get; init; } = true;
}

/// <summary>Gezogene Nummern einer Variablen.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name.</param>
/// <param name="Before">Stand davor in der Dateiform von Plakette; damit lassen sich die Etiketten berechnen.</param>
/// <param name="After">Stand danach.</param>
/// <param name="Values">Fertige Werte je Etikett oder <c>null</c>.</param>
public sealed record DrawnVariable(string Id, string Name, JsonElement Before, JsonElement After, IReadOnlyList<string>? Values);

/// <summary>Rechte, von denen eines genügt.</summary>
internal static class VariablesAccess
{
    /// <summary>Wirft 403, wenn keines der Rechte da ist.</summary>
    public static void RequireAny(IAccess access, params string[] permissions)
    {
        if (!permissions.Any(access.Has)) access.Require(permissions[0]);
    }
}

/// <summary>Globale Variablen: Pflege, Stand, Reservierung, Verlauf, Austausch mit Plakette.</summary>
internal sealed class GlobalVariableService(Db db, ISettings settings, IAuditLog audit, IEventHub events, Clock clock, IServiceProvider services) : IGlobalVariables
{
    /// <summary>So viele Etiketten je Aufruf von <see cref="DrawAsync"/>.</summary>
    public const int MaxDrawnCount = 100_000;

    /// <summary>So viele fertige Werte liefert ein Aufruf höchstens.</summary>
    public const int MaxDrawnValues = 10_000;

    private const int MaxNames = 100;
    private static readonly string[] Users = [Permissions.VariablesView, Permissions.ClientConnect];

    private static readonly ListDefinition Variables = new ListDefinition("v.*", "variables_globals v", "v.id")
        .Text("name", "v.name", "v.name_key").Token("kind", "v.kind", sortable: true).Text("value", "v.value").Text("description", "COALESCE(v.description, '')").Flag("exhausted", "v.exhausted")
        .Time("valueChangedAt", "v.value_changed_at").Time("updatedAt", "v.updated_at").Time("createdAt", "v.created_at")
        .Search("v.name", "COALESCE(v.description, '')", "v.value").DefaultSort("name");

    private static readonly ListDefinition Changes = new ListDefinition("h.*", "variables_values h", "h.id")
        .Time("changedAt", "h.changed_at").Token("change", "h.change").Text("changedBy", "h.changed_by").Search("h.new_value", "COALESCE(h.old_value, '')", "h.changed_by").DefaultSort("-changedAt").CountUpTo(10_000);

    // ---- Vertrag für andere Module ----

    public async Task<IReadOnlyDictionary<string, GlobalVariable>> ReadAsync(IReadOnlyCollection<string> names, CancellationToken ct = default)
    {
        if (names.Count == 0) return new Dictionary<string, GlobalVariable>(StringComparer.OrdinalIgnoreCase);
        var zone = await ZoneAsync(ct);
        var rows = await db.ReadAsync(r => r.QueryAsync<Row>("SELECT * FROM variables_globals WHERE name_key {IN keys}", new { keys = JsonList.Of(names.Select(NameKey.Of).Distinct()) }), ct);
        return rows.ToDictionary(r => r.Name, r => r.ToVariable(zone), StringComparer.OrdinalIgnoreCase);
    }

    public async Task<GlobalReservation> ReserveAsync(
        DbTx tx, Actor actor, IReadOnlyCollection<string> names, Func<IReadOnlyDictionary<string, GlobalVariable>, IReadOnlyDictionary<string, GlobalVariable>> advance)
    {
        ArgumentNullException.ThrowIfNull(advance);
        return (await ReserveAsync(tx, actor, names, advance, "reserved", null)).Reservation;
    }

    public async Task SetAsync(DbTx tx, IAccess access, string name, string value)
    {
        access.Require(Permissions.VariablesManage);
        var row = await tx.FirstAsync<Row>("SELECT * FROM variables_globals WHERE name_key = @key", new { key = NameKey.Of(name) }) ?? throw VariablesErrors.VariableUnknown.With(("name", name));
        await SetCoreAsync(tx, access, await LockAsync(tx, row.Id), value, null);
    }

    // ---- Pflege ----

    public async Task<Page<VariableItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        VariablesAccess.RequireAny(access, Users);
        var zone = await ZoneAsync(ct);
        return (await db.ReadAsync(r => Variables.PageAsync<Row>(r, query), ct)).Select(row => Item(row, zone));
    }

    /// <summary>Eine Variable nach Kennung oder Name.</summary>
    public async Task<VariableItem> GetAsync(IAccess access, string idOrName, CancellationToken ct = default)
    {
        VariablesAccess.RequireAny(access, Users);
        var zone = await ZoneAsync(ct);
        return Item(await db.ReadAsync(r => FindAsync(r, idOrName), ct), zone);
    }

    public async Task<VariableItem> CreateAsync(IAccess access, VariableInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesManage);
        var variable = new GlobalVariable { Id = Ids.New(), Value = input.Value.Value ?? "" };
        Apply(variable, input);
        GlobalRules.Normalize(variable);
        var validation = new Validation();
        GlobalRules.Check(variable, validation);
        validation.ThrowIfInvalid();
        var zone = await ZoneAsync(ct);
        return await db.WriteAsync(async tx => Item(await InsertAsync(tx, access, variable, "created", "variable.created"), zone), ct);
    }

    public async Task<VariableItem> UpdateAsync(IAccess access, string id, VariableInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesManage);
        if (input.Value.HasValue) throw new Validation().Add("value", "variables.valueSeparate").ToException();
        var zone = await ZoneAsync(ct);
        return await db.WriteAsync(async tx =>
        {
            var row = await LockAsync(tx, id);
            if (row.Version != version) throw CommonErrors.Changed.With(("version", row.Version));
            var variable = row.ToVariable(null);
            Apply(variable, input);
            return Item(await ReplaceAsync(tx, access, row, variable, "rules", "variable.updated"), zone);
        }, ct);
    }

    /// <summary>Setzt den Wert. Ein Zähler beginnt damit eine neue Reihe; der Aufrufer trägt die Verantwortung für schon vergebene Nummern.</summary>
    public async Task<VariableItem> SetValueAsync(IAccess access, string id, VariableValue input, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesManage);
        var zone = await ZoneAsync(ct);
        return await db.WriteAsync(async tx => Item(await SetCoreAsync(tx, access, await LockAsync(tx, id), input.Value ?? "", input.Expected), zone), ct);
    }

    public Task DeleteAsync(IAccess access, string id, int? version, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesManage);
        return db.WriteAsync(async tx =>
        {
            var row = await LockAsync(tx, id);
            if (version is not null && row.Version != version) throw CommonErrors.Changed.With(("version", row.Version));
            await tx.ExecuteOneAsync("DELETE FROM variables_globals WHERE id = @id", new { id });
            await RecordAsync(tx, access.Actor, "variable.deleted", row, new AuditChanges().Add("value", row.Value, null), "deleted");
        }, ct);
    }

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesManage);
        return action == "delete" ? BulkResult.RunAsync(ids, id => DeleteAsync(access, id, null, ct)) : throw BulkInput.UnknownAction();
    }

    public async Task<Page<VariableChange>> HistoryAsync(IAccess access, string id, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesView);
        return await db.ReadAsync(async r =>
        {
            var row = await FindAsync(r, id);
            var page = await Changes.PageAsync<ChangeRow>(r, query, "h.variable_id = @variable", new { variable = row.Id });
            return page.Select(c => new VariableChange(c.Id, c.ChangedAt, PrincipalRef.FromColumn(c.ChangedBy), c.Change, c.OldValue, c.NewValue, c.Amount));
        }, ct);
    }

    /// <summary>Vorlagen, die eine der Variablen benutzen, und was diese Vorlagen druckt.</summary>
    public async Task<UsageInfo> UsageAsync(IAccess access, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesView);
        var names = await db.ReadAsync(r => r.QueryAsync<string>("SELECT name FROM variables_globals WHERE id {IN ids}", new { ids = JsonList.Of(ids) }), ct);
        return await services.GetRequiredService<UsageService>().OfAsync(access, [], "global", names, ct);
    }

    // ---- Nummern ziehen ----

    /// <summary>
    /// Zieht Nummern für einen Arbeitsplatz oder ein Programm: alle genannten Variablen zusammen, unteilbar. Was gezogen ist, gilt als vergeben,
    /// auch wenn nie gedruckt wird. Steht im Verlauf der Werte, nicht im Systemverlauf: Es ist Betrieb, keine Verwaltung.
    /// </summary>
    public async Task<IReadOnlyList<DrawnVariable>> DrawAsync(IAccess access, DrawRequest input, CancellationToken ct = default)
    {
        VariablesAccess.RequireAny(access, Permissions.VariablesManage, Permissions.PrintSubmit, Permissions.ClientPrint);
        var validation = new Validation();
        var names = (input.Variables ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0) validation.Add("variables", "common.required");
        else if (names.Count > MaxNames) validation.Add("variables", "common.tooMany", ("max", MaxNames));
        validation.Range("count", input.Count, 1, input.Values ? MaxDrawnValues / Math.Max(1, names.Count) : MaxDrawnCount);
        validation.ThrowIfInvalid();

        var time = TimeZoneInfo.ConvertTime(clock.Now, await ZoneAsync(ct));
        var (reservation, rows) = await db.WriteAsync(async tx =>
        {
            var found = new List<string>();
            foreach (var name in names) found.Add((await FindAsync(tx, name)).Name);
            return await ReserveAsync(tx, access.Actor, found, before => GlobalCounters.Advance(before, input.Count, time), "drawn", input.Count);
        }, ct);
        return
        [
            .. rows.OrderBy(r => r.NameKey, StringComparer.Ordinal).Select(row =>
            {
                var before = reservation.Before[row.Name];
                IReadOnlyList<string>? values = null;
                if (input.Values)
                {
                    var engine = GlobalCounters.Engine(before, time);
                    values = [.. Enumerable.Range(0, input.Count).Select(i => GlobalCounters.Output(engine, i) ?? "")];
                }
                return new DrawnVariable(row.Id, row.Name, Json(before), Json(reservation.After[row.Name]), values);
            }),
        ];

        static JsonElement Json(GlobalVariable variable) => JsonSerializer.SerializeToElement(variable, GlobalRules.File);
    }

    // ---- Austausch mit Plakette und anderen Servern ----

    /// <summary>Regeln aller Variablen. Zähler stehen auf ihrem Anfang: Der Stand gehört dem Server, auf dem sie zählen.</summary>
    internal static async Task<IReadOnlyList<(string Id, GlobalVariable Variable)>> DefinitionsAsync(DbSession session) =>
    [
        .. (await session.QueryAsync<Row>("SELECT * FROM variables_globals ORDER BY name_key")).Select(row =>
        {
            var variable = row.ToVariable(null).Clone();
            (variable.RepeatState, variable.LastTime) = (0, null);
            if (variable.Kind == GlobalVariableKind.Counter) variable.Value = "";
            GlobalRules.Normalize(variable);
            return (row.Id, variable);
        }),
    ];

    /// <summary>Alle (oder die genannten) Variablen in der Dateiform von Plakette.</summary>
    public async Task<byte[]> ExportAsync(IAccess access, IReadOnlyList<string>? ids, CancellationToken ct = default)
    {
        access.Require(Permissions.VariablesView);
        var zone = await ZoneAsync(ct);
        var rows = await db.ReadAsync(r => ids is null
            ? r.QueryAsync<Row>("SELECT * FROM variables_globals ORDER BY name_key")
            : r.QueryAsync<Row>("SELECT * FROM variables_globals WHERE id {IN ids} ORDER BY name_key", new { ids = JsonList.Of(ids) }), ct);
        return VariableFile.Write(rows.Select(r => r.ToVariable(zone)));
    }

    /// <summary>
    /// Übernimmt eine Datei von Plakette. Mit <see cref="ImportOptions.Preview"/> wird nur gezeigt, was geschähe. Fehlerhafte Einträge werden
    /// gemeldet und übergangen; die übrigen kommen zusammen in einer Transaktion.
    /// </summary>
    public async Task<ImportResult> ImportAsync(IAccess access, byte[] file, ImportOptions options, CancellationToken ct = default, Func<DbTx, ImportResult, Task>? also = null)
    {
        access.Require(Permissions.VariablesManage);
        var entries = VariableFile.Read(file);
        return options.Preview
            ? await db.SnapshotAsync(r => ImportCoreAsync(r, null, access, entries, options), ct)
            : await db.WriteAsync(async tx =>
            {
                var result = await ImportCoreAsync(tx, tx, access, entries, options);
                if (also is not null) await also(tx, result);
                return result;
            }, ct);
    }

    private async Task<ImportResult> ImportCoreAsync(DbSession session, DbTx? tx, IAccess access, IReadOnlyList<GlobalVariable> entries, ImportOptions options)
    {
        var results = new List<ImportEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries.OrderBy(e => NameKey.Of(e.Name), StringComparer.Ordinal))
        {
            var variable = entry.Clone();
            GlobalRules.Normalize(variable);
            var key = NameKey.Of(variable.Name);
            var row = await session.FirstAsync<Row>("SELECT * FROM variables_globals WHERE name_key = @key", new { key });
            var validation = new Validation();
            if (!seen.Add(key)) validation.Add("name", "variables.duplicateInFile");
            var keepValue = row is not null && (options.KeepValues || row.Kind != EnumText.Of(variable.Kind));
            if (keepValue && row!.Kind == EnumText.Of(variable.Kind))
            {
                var now = row.ToVariable(null);
                (variable.Value, variable.RepeatState, variable.LastTime) = (now.Value, now.RepeatState, now.LastTime);
            }
            GlobalRules.Check(variable, validation);
            if (validation.Ok) variable = Settle(variable);
            var action = !validation.Ok ? "invalid" : row is null ? "create" : !options.Overwrite ? "skip" : Same(row, variable) ? "unchanged" : "update";
            results.Add(new ImportEntry(variable.Name, variable.Kind, action, row?.Value, variable.Value, validation.Ok ? null : validation.Fields));
            if (tx is null) continue;
            if (action == "create")
            {
                variable.Id = Ids.New();
                await InsertAsync(tx, access, variable, "imported", "variable.imported");
            }
            else if (action == "update") await ReplaceAsync(tx, access, await LockAsync(tx, row!.Id), variable, "imported", "variable.imported");
        }
        return new ImportResult(results);

        static bool Same(Row row, GlobalVariable variable) =>
            row.Name == variable.Name && (row.Description ?? "") == variable.Description && row.Rules == GlobalRules.WriteRules(variable) && row.Value == variable.Value &&
            row.ToVariable(null).RepeatState == variable.RepeatState;
    }

    // ---- Innenleben ----

    private async Task<(GlobalReservation Reservation, IReadOnlyList<Row> Rows)> ReserveAsync(
        DbTx tx, Actor actor, IReadOnlyCollection<string> names, Func<IReadOnlyDictionary<string, GlobalVariable>, IReadOnlyDictionary<string, GlobalVariable>> advance, string change, int? amount)
    {
        var zone = Zone(await settings.GetAsync<GeneralSettings>(tx));
        var rows = new List<Row>();
        // Immer in derselben Reihenfolge sperren, dann warten Aufträge aufeinander statt im Kreis.
        foreach (var key in names.Select(NameKey.Of).Distinct().Order(StringComparer.Ordinal))
        {
            // Ein UPDATE sperrt die Zeile auf beiden Datenbanken und liefert den zuletzt festgeschriebenen Stand.
            if (await tx.FirstAsync<Row>("UPDATE variables_globals SET name_key = name_key WHERE name_key = @key RETURNING *", new { key }) is { } row) rows.Add(row);
        }
        var before = rows.ToDictionary(r => r.Name, r => r.ToVariable(zone), StringComparer.OrdinalIgnoreCase);
        var given = advance(before.ToDictionary(v => v.Key, v => v.Value.Clone(), StringComparer.OrdinalIgnoreCase));
        var after = new Dictionary<string, GlobalVariable>(StringComparer.OrdinalIgnoreCase);
        var now = clock.UnixMs;
        var by = actor.ToRef().ToColumn();
        foreach (var row in rows)
        {
            if (!given.TryGetValue(row.Name, out var next))
            {
                // Die Daten-Engine lässt einen Zähler weg, der nicht weiterkommt. Ihn stehen zu lassen, vergäbe seine Nummern doppelt.
                if (row.Kind == EnumText.Of(GlobalVariableKind.Counter)) throw VariablesErrors.CounterTooShort.With(("name", row.Name), ("count", amount));
                next = before[row.Name];
            }
            after[row.Name] = next;
            var exhausted = GlobalCounters.IsExhausted(next);
            if (next.Value == row.Value && next.RepeatState == row.RepeatState && next.LastTime == row.LastTime && exhausted == row.Exhausted) continue;
            await StoreValueAsync(tx, row, next, exhausted, now, by);
            await HistoryAsync(tx, row, next.Value, change, amount, now, by);
            events.PublishAfter(tx, VariablesTopics.Variables, new { id = row.Id, change = "value" });
            if (exhausted && !row.Exhausted) events.PublishAfter(tx, "notices", new { refresh = true });
        }
        return (new GlobalReservation(before, after), rows);
    }

    private async Task<Row> SetCoreAsync(DbTx tx, IAccess access, Row row, string value, string? expected)
    {
        if (expected is not null && expected != row.Value) throw VariablesErrors.ValueChanged.With(("value", row.Value));
        var variable = row.ToVariable(null);
        if (variable.Kind == GlobalVariableKind.Counter) value = value.Trim();
        var validation = new Validation();
        if (variable.Kind == GlobalVariableKind.Counter && value.Length == 0) validation.Add("value", "common.required");
        else GlobalRules.CheckValue(variable, "value", value, validation);
        if (!validation.Ok) throw new ApiException(VariablesErrors.ValueInvalid.Status, VariablesErrors.ValueInvalid.Code, VariablesErrors.ValueInvalid.Key, new Dictionary<string, object?> { ["name"] = row.Name }) { Fields = validation.Fields };
        if (value == row.Value && row.RepeatState == 0 && !row.Exhausted) return row;
        var now = clock.UnixMs;
        var by = access.Actor.ToRef().ToColumn();
        (variable.Value, variable.RepeatState, variable.LastTime) = (value, 0, variable.Kind == GlobalVariableKind.Counter ? clock.Now : null);
        await StoreValueAsync(tx, row, variable, false, now, by);
        if (row.Exhausted) events.PublishAfter(tx, "notices", new { refresh = true });
        await HistoryAsync(tx, row, value, "set", null, now, by);
        await RecordAsync(tx, access.Actor, "variable.valueSet", row, new AuditChanges().Add("value", row.Value, value), "value");
        return await FindAsync(tx, row.Id);
    }

    private static Task StoreValueAsync(DbTx tx, Row row, GlobalVariable next, bool exhausted, long now, string by) => tx.ExecuteOneAsync(
        "UPDATE variables_globals SET value = @Value, repeat_state = @RepeatState, last_time = @LastTime, exhausted = @exhausted, value_changed_at = @now, value_changed_by = @by WHERE id = @Id",
        new { next.Value, next.RepeatState, next.LastTime, exhausted, now, by, row.Id });

    private static Task HistoryAsync(DbTx tx, Row row, string value, string change, int? amount, long now, string by) => tx.ExecuteAsync(
        "INSERT INTO variables_values (id, variable_id, changed_at, changed_by, change, old_value, new_value, amount) VALUES (@id, @VariableId, @now, @by, @change, @old, @value, @amount)",
        new { id = Ids.New(), VariableId = row.Id, now, by, change, old = change is "created" or "imported" && row.Version == 0 ? null : row.Value, value, amount });

    private async Task<Row> InsertAsync(DbTx tx, IAccess access, GlobalVariable variable, string change, string action)
    {
        await RequireFreeNameAsync(tx, variable.Name, variable.Id);
        var now = clock.UnixMs;
        var by = access.Actor.ToRef().ToColumn();
        await tx.ExecuteAsync(
            """
            INSERT INTO variables_globals (id, name, name_key, description, kind, rules, value, repeat_state, last_time, exhausted, value_changed_at, value_changed_by, created_at, created_by, updated_at, updated_by, version)
            VALUES (@Id, @Name, @nameKey, @description, @kind, @rules, @Value, @RepeatState, @LastTime, @exhausted, @now, @by, @now, @by, @now, @by, 1)
            """,
            new
            {
                variable.Id, variable.Name, nameKey = NameKey.Of(variable.Name), description = variable.Description.Length == 0 ? null : variable.Description, kind = EnumText.Of(variable.Kind),
                rules = GlobalRules.WriteRules(variable), variable.Value, variable.RepeatState, variable.LastTime, exhausted = GlobalCounters.IsExhausted(variable), now, by,
            });
        var row = await FindAsync(tx, variable.Id);
        await HistoryAsync(tx, row with { Version = 0 }, variable.Value, change, null, now, by);
        await RecordAsync(tx, access.Actor, action, row, Difference(new GlobalVariable { Name = "" }, variable), "created");
        return row;
    }

    private async Task<Row> ReplaceAsync(DbTx tx, IAccess access, Row row, GlobalVariable variable, string change, string action)
    {
        var kindChanged = row.Kind != EnumText.Of(variable.Kind);
        if (kindChanged) (variable.RepeatState, variable.LastTime) = (0, null);
        GlobalRules.Normalize(variable);
        if (kindChanged) GlobalCounters.WithExhausted(variable, false);
        if (kindChanged && !GlobalRules.Fits(variable, variable.Value))
        {
            // „A-17“ ist als Zähler kein Stand: dann beginnt die neue Art mit ihrem Startwert.
            variable.Value = "";
            GlobalRules.Normalize(variable);
        }
        var validation = new Validation();
        GlobalRules.Check(variable, validation);
        validation.ThrowIfInvalid();
        if (NameKey.Of(variable.Name) != row.NameKey) await RequireFreeNameAsync(tx, variable.Name, row.Id);
        var changes = Difference(row.ToVariable(null), variable);
        if (!changes.Any) return row;
        var now = clock.UnixMs;
        var by = access.Actor.ToRef().ToColumn();
        // Neue Grenzen können einem erschöpften Zähler wieder Nummern geben.
        variable = Settle(variable);
        var exhausted = GlobalCounters.IsExhausted(variable);
        await tx.ExecuteOneAsync(
            """
            UPDATE variables_globals SET name = @Name, name_key = @nameKey, description = @description, kind = @kind, rules = @rules, value = @Value, repeat_state = @RepeatState, last_time = @LastTime,
                exhausted = @exhausted, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id
            """,
            new
            {
                row.Id, variable.Name, nameKey = NameKey.Of(variable.Name), description = variable.Description.Length == 0 ? null : variable.Description, kind = EnumText.Of(variable.Kind),
                rules = GlobalRules.WriteRules(variable), variable.Value, variable.RepeatState, variable.LastTime, exhausted, now, by,
            });
        if (variable.Value != row.Value)
        {
            await tx.ExecuteAsync("UPDATE variables_globals SET value_changed_at = @now, value_changed_by = @by WHERE id = @Id", new { row.Id, now, by });
            await HistoryAsync(tx, row, variable.Value, change, null, now, by);
        }
        await RecordAsync(tx, access.Actor, action, row with { Name = variable.Name }, changes, "updated");
        return await FindAsync(tx, row.Id);
    }

    /// <summary>Wie <see cref="GlobalCounters.Settle"/>, ohne Neubeginn mit Datum und Uhrzeit: Den bestimmt erst der nächste Auftrag.</summary>
    private GlobalVariable Settle(GlobalVariable variable)
    {
        var last = variable.LastTime;
        variable.LastTime = null;
        var settled = GlobalCounters.Settle(variable, clock.Now);
        settled.LastTime = variable.LastTime = last;
        return settled;
    }

    private static void Apply(GlobalVariable variable, VariableInput input)
    {
        variable.Name = input.Name.Or(variable.Name) ?? "";
        variable.Description = input.Description.Or(variable.Description) ?? "";
        variable.Kind = input.Kind.Or(variable.Kind);
        variable.Prefix = input.Prefix.Or(variable.Prefix);
        variable.Suffix = input.Suffix.Or(variable.Suffix);
        variable.Minimum = input.Minimum.Or(variable.Minimum);
        variable.Maximum = input.Maximum.Or(variable.Maximum);
        variable.Allowed = input.Allowed.Or(variable.Allowed);
        variable.CustomCharacters = input.CustomCharacters.Or(variable.CustomCharacters);
        variable.Padding = input.Padding.Or(variable.Padding);
        variable.PadCharacter = input.PadCharacter.Or(variable.PadCharacter) ?? " ";
        variable.FixedLength = input.FixedLength.Or(variable.FixedLength);
        variable.Length = input.Length.Or(variable.Length);
        variable.Mode = input.Mode.Or(variable.Mode);
        variable.Step = input.Step.Or(variable.Step);
        variable.RepeatEach = input.RepeatEach.Or(variable.RepeatEach);
        variable.RolloverAtLimits = input.RolloverAtLimits.Or(variable.RolloverAtLimits);
        variable.ResetValue = input.ResetValue.Or(variable.ResetValue);
        if (input.DateReset.HasValue) variable.DateReset = input.DateReset.Value is { } reset ? new CounterDateReset { Kind = reset.Kind, Day = reset.Day, Time = reset.Time } : null;
    }

    private static AuditChanges Difference(GlobalVariable old, GlobalVariable current) => new AuditChanges()
        .Add("name", old.Name, current.Name).Add("description", old.Description, current.Description).Add("kind", old.Kind, current.Kind).Add("value", old.Value, current.Value)
        .Add("prefixText", old.Prefix, current.Prefix).Add("suffixText", old.Suffix, current.Suffix).Add("minimum", old.Minimum, current.Minimum).Add("maximum", old.Maximum, current.Maximum)
        .Add("allowed", old.Allowed, current.Allowed).Add("customCharacters", old.CustomCharacters, current.CustomCharacters).Add("padding", old.Padding, current.Padding).Add("padCharacter", old.PadCharacter, current.PadCharacter)
        .Add("fixedLength", old.FixedLength, current.FixedLength).Add("length", old.Length, current.Length).Add("mode", old.Mode, current.Mode).Add("step", old.Step, current.Step).Add("repeatEach", old.RepeatEach, current.RepeatEach)
        .Add("rolloverAtLimits", old.RolloverAtLimits, current.RolloverAtLimits).Add("resetValue", old.ResetValue, current.ResetValue).Add("dateReset", Reset(old), Reset(current));

    private static DateResetInput? Reset(GlobalVariable variable) => variable.DateReset is { } reset ? new DateResetInput { Kind = reset.Kind, Day = reset.Day, Time = reset.Time } : null;

    private static async Task<Row> FindAsync(DbSession session, string idOrName) =>
        await session.FirstAsync<Row>("SELECT * FROM variables_globals WHERE id = @idOrName", new { idOrName })
        ?? await session.FirstAsync<Row>("SELECT * FROM variables_globals WHERE name_key = @key", new { key = NameKey.Of(idOrName) })
        ?? throw VariablesErrors.VariableUnknown.With(("name", idOrName));

    /// <summary>Sperrt die Zeile, damit zwischen Lesen und Schreiben kein Auftrag weiterzählt.</summary>
    private static async Task<Row> LockAsync(DbTx tx, string id) =>
        await tx.FirstAsync<Row>("UPDATE variables_globals SET name_key = name_key WHERE id = @id RETURNING *", new { id }) ?? throw VariablesErrors.VariableUnknown.With(("name", id));

    private static async Task RequireFreeNameAsync(DbTx tx, string name, string id)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM variables_globals WHERE name_key = @key AND id <> @id", new { key = NameKey.Of(name), id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    private async Task RecordAsync(DbTx tx, Actor actor, string action, Row row, AuditChanges changes, string change)
    {
        await audit.AppendAsync(tx, actor, new AuditEntry("variables", action) { Target = new AuditTarget("variable", row.Id, row.Name), Changes = changes.Items });
        events.PublishAfter(tx, VariablesTopics.Variables, new { id = row.Id, change });
    }

    private async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct) => Zone(await settings.GetAsync<GeneralSettings>(ct));

    private static TimeZoneInfo Zone(GeneralSettings general) => TimeZoneInfo.TryFindSystemTimeZoneById(general.TimeZone, out var zone) ? zone : TimeZoneInfo.Utc;

    private VariableItem Item(Row row, TimeZoneInfo zone)
    {
        var now = TimeZoneInfo.ConvertTime(clock.Now, zone);
        // Ein erschöpfter Zähler, der mit Datum oder Uhrzeit neu beginnt, gilt wieder.
        var variable = GlobalCounters.Settle(row.ToVariable(zone), now);
        var exhausted = GlobalCounters.IsExhausted(variable);
        return new VariableItem
        {
            Id = row.Id, Name = row.Name, Description = row.Description, Kind = variable.Kind, Value = row.Value,
            Output = exhausted ? null : GlobalCounters.Output(GlobalCounters.Engine(variable, now), 0),
            Prefix = variable.Prefix, Suffix = variable.Suffix, Minimum = variable.Minimum, Maximum = variable.Maximum, Allowed = variable.Allowed, CustomCharacters = variable.CustomCharacters, Padding = variable.Padding,
            PadCharacter = variable.PadCharacter, FixedLength = variable.FixedLength, Length = variable.Length, Mode = variable.Mode, Step = variable.Step, RepeatEach = variable.RepeatEach, RepeatState = Math.Max(0, variable.RepeatState),
            RolloverAtLimits = variable.RolloverAtLimits, ResetValue = variable.ResetValue, DateReset = Reset(variable), LastTime = row.LastTime, Exhausted = exhausted, Remaining = GlobalRules.Remaining(variable),
            ValueChangedAt = row.ValueChangedAt, ValueChangedBy = PrincipalRef.FromColumn(row.ValueChangedBy), CreatedAt = row.CreatedAt, CreatedBy = PrincipalRef.FromColumn(row.CreatedBy),
            UpdatedAt = row.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(row.UpdatedBy), Version = row.Version,
        };
    }

    private sealed record Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string NameKey { get; set; } = "";
        public string? Description { get; set; }
        public string Kind { get; set; } = "";
        public string Rules { get; set; } = "{}";
        public string Value { get; set; } = "";
        public int RepeatState { get; set; }
        public DateTimeOffset? LastTime { get; set; }
        public bool Exhausted { get; set; }
        public DateTimeOffset ValueChangedAt { get; set; }
        public string ValueChangedBy { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public string CreatedBy { get; set; } = "";
        public DateTimeOffset UpdatedAt { get; set; }
        public string UpdatedBy { get; set; } = "";
        public int Version { get; set; }

        /// <summary>Variable für Plakette; der Zeitpunkt in <paramref name="zone"/>, denn „neuer Tag“ meint den Tag des Werks.</summary>
        public GlobalVariable ToVariable(TimeZoneInfo? zone)
        {
            var variable = GlobalRules.ReadRules(Rules);
            (variable.Id, variable.Name, variable.Description, variable.Kind, variable.Value, variable.RepeatState) = (Id, Name, Description ?? "", EnumText.Parse<GlobalVariableKind>(Kind), Value, RepeatState);
            variable.LastTime = LastTime is { } time && zone is not null ? TimeZoneInfo.ConvertTime(time, zone) : LastTime;
            return GlobalCounters.WithExhausted(variable, Exhausted);
        }
    }

    private sealed class ChangeRow
    {
        public string Id { get; set; } = "";
        public DateTimeOffset ChangedAt { get; set; }
        public string ChangedBy { get; set; } = "";
        public string Change { get; set; } = "";
        public string? OldValue { get; set; }
        public string NewValue { get; set; } = "";
        public int? Amount { get; set; }
    }
}
