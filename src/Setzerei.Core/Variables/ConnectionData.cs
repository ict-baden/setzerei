// SPDX-License-Identifier: MIT
using System.Data;
using System.Data.Common;
using System.Data.Odbc;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Plakette.Core.Data.Databases;
using Plakette.Core.Data;
using Setzerei.Core.Data;
using DatabaseKind = Plakette.Core.Data.DatabaseKind;

namespace Setzerei.Core.Variables;

/// <summary>Vergleich in einer <see cref="DataQuery"/>.</summary>
public enum DataComparison
{
    /// <summary>Gleich; ein leerer Wert trifft auch <c>NULL</c>.</summary>
    Equal,

    /// <summary>Größer.</summary>
    Greater,
}

/// <summary>Bedingung an eine Spalte.</summary>
/// <param name="Column">Spalte.</param>
/// <param name="Value">Wert als Text; Zahlen mit Punkt, Datum wie <c>2026-05-31</c>.</param>
/// <param name="Comparison">Vergleich.</param>
public sealed record DataCondition(string Column, string Value, DataComparison Comparison = DataComparison.Equal);

/// <summary>Zeilen, deren Spalte einen dieser Werte hat.</summary>
/// <param name="Column">Spalte.</param>
/// <param name="Values">Werte.</param>
public sealed record DataKeys(string Column, IReadOnlyList<string> Values);

/// <summary>Zeilen einer Tabelle lesen (<see cref="IDataConnections.ReadAsync"/>).</summary>
public sealed record DataQuery
{
    /// <summary>Tabelle, Ansicht oder Arbeitsblatt; bei Textdateien ohne Bedeutung.</summary>
    public string? Table { get; init; }

    /// <summary>Gelesene Spalten in dieser Reihenfolge; leer = alle.</summary>
    public IReadOnlyList<string> Columns { get; init; } = [];

    /// <summary>Alle Bedingungen gelten zusammen. Ob Groß- und Kleinschreibung zählt, bestimmt die Datenbank.</summary>
    public IReadOnlyList<DataCondition> Where { get; init; } = [];

    /// <summary>Nur Zeilen mit einem dieser Werte; <c>null</c> = keine Einschränkung.</summary>
    public DataKeys? OneOf { get; init; }

    /// <summary>Suchwörter, die in einer der <see cref="SearchColumns"/> vorkommen; leer = alle Zeilen.</summary>
    public string? Search { get; init; }

    /// <summary>
    /// Durchsuchte Spalten; <c>null</c> = alle gelesenen. Wer Spalten liest, die der Fragende nicht sehen darf, nennt sie hier nicht: Sonst verrät
    /// schon die Trefferliste ihren Inhalt.
    /// </summary>
    public IReadOnlyList<string>? SearchColumns { get; init; }

    /// <summary>Gleiche Zeilen nur einmal; nicht zusammen mit <see cref="KeyColumn"/>.</summary>
    public bool Distinct { get; init; }

    /// <summary>Sortiert nach dieser Spalte; <c>null</c> = wie in der Quelle.</summary>
    public string? OrderBy { get; init; }

    /// <summary>Absteigend sortieren.</summary>
    public bool Descending { get; init; }

    /// <summary>Höchstens so viele Zeilen; ohne <see cref="Unattended"/> höchstens <see cref="MaxLimit"/>.</summary>
    public int Limit { get; init; } = 50;

    /// <summary>
    /// Spalte, an der die Zeilen später wiedererkannt werden. Ihre Werte stehen dann ungekürzt in <see cref="DataRows.Keys"/>, so wie
    /// <see cref="DataWrite.Key"/> sie braucht.
    /// </summary>
    public string? KeyColumn { get; init; }

    /// <summary>
    /// Ohne wartenden Menschen, z. B. für eine Automatik: Die Abfrage bekommt eigene Plätze, damit keine Oberfläche auf sie wartet. Passt ein Wert
    /// nicht zum Typ seiner Spalte, ist das ein Fehler der Einrichtung; sonst hat jemand etwas eingegeben, das es eben nicht gibt.
    /// </summary>
    public bool Unattended { get; init; }

    /// <summary>Mehr Zeilen liefert eine Auswahl für Menschen nicht.</summary>
    public const int MaxLimit = 1000;
}

/// <summary>Gelesene Zeilen.</summary>
/// <param name="Columns">Spalten in ihrer Reihenfolge.</param>
/// <param name="Rows">Werte als Text; <c>null</c> = kein Wert. Lesbar, aber nicht immer vollständig: Bei einem Zeitpunkt fehlen die Sekunden.</param>
/// <param name="More">Es gibt weitere Zeilen.</param>
public sealed record DataRows(IReadOnlyList<ConnectionColumn> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows, bool More)
{
    /// <summary>Je Zeile der ungekürzte Wert aus <see cref="DataQuery.KeyColumn"/>; <c>null</c>, wenn keine verlangt war.</summary>
    public IReadOnlyList<string?>? Keys { get; init; }
}

/// <summary>Art einer Änderung.</summary>
public enum DataWriteKind
{
    /// <summary>Neue Zeile.</summary>
    Insert,

    /// <summary>Werte vorhandener Zeilen setzen.</summary>
    Update,

    /// <summary>Zeilen löschen.</summary>
    Delete,
}

/// <summary>Eine Änderung an einer Tabelle.</summary>
public sealed record DataWrite
{
    /// <summary>Art.</summary>
    public required DataWriteKind Kind { get; init; }

    /// <summary>Tabelle.</summary>
    public required string Table { get; init; }

    /// <summary>Neue Werte nach Spalte; ein leerer Text wird bei Spalten, die keinen Text enthalten, zu <c>NULL</c>.</summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();

    /// <summary>Zeilen, um die es geht; bei Ändern und Löschen Pflicht, damit nie eine ganze Tabelle getroffen wird.</summary>
    public IReadOnlyDictionary<string, string> Key { get; init; } = new Dictionary<string, string>();

    /// <summary>Gemeint ist genau eine Zeile: Trifft der Schlüssel keine oder mehrere, ändert sich nichts, und das Ergebnis sagt, wie viele es sind.</summary>
    public bool Single { get; init; }
}

internal sealed partial class ConnectionService
{
    /// <summary>Zugriffe der Automatik (<see cref="DataQuery.Unattended"/>); getrennt von den Proben, damit eine Oberfläche nicht auf sie wartet.</summary>
    private readonly SemaphoreSlim _transfers = new(8);

    public async Task<DataRows> ReadAsync(string connectionId, DataQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Limit, 1);
        if (!query.Unattended) ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Limit, DataQuery.MaxLimit);
        if (query is { Distinct: true, KeyColumn: not null }) throw new ArgumentException("Zusammengefasste Zeilen haben keinen Schlüssel.", nameof(query));
        var (definition, replace) = await DefinitionAsync(connectionId, ct);
        // Doppelte fallen erst nach dem Lesen weg; ein Vielfaches genügt für Auswahllisten, ohne eine große Tabelle ganz zu laden.
        var limit = query.Distinct ? DataQuery.MaxLimit * 10 : query.Limit + 1;
        return await ProbeAsync(definition, replace, DatabaseContext.DefaultMaxRecords, (source, context, token) => Rows(source, context, query, limit, token), ct, query.Unattended ? _transfers : _probes);
    }

    private static DataRows Rows(DatabaseSource source, DatabaseContext context, DataQuery query, int limit, CancellationToken ct)
    {
        var table = source.Kind == DatabaseKind.Csv ? null : query.Table;
        if (source.Kind != DatabaseKind.Csv && string.IsNullOrWhiteSpace(table)) throw CommonErrors.BadRequest.With(("name", "table"));
        var known = DatabaseReader.Fields(source, table, context, new Dictionary<string, string>(), ct);
        var fields = new List<DatabaseField>();
        var byColumn = new Dictionary<string, DatabaseField>(StringComparer.OrdinalIgnoreCase);
        List<DatabaseField> shown = query.Columns.Count == 0 ? [.. known.Select(Add)] : [.. query.Columns.Select(Field)];
        var columns = shown.Select(f => new ConnectionColumn(f.Column!, f.Type, f.NativeType)).ToList();
        var none = new DataRows(columns, [], false);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var filter = new FilterGroup();
        foreach (var condition in query.Where)
        {
            var field = Field(condition.Column);
            if (condition is { Comparison: DataComparison.Equal, Value.Length: 0 }) filter.Conditions.Add(new FilterCondition { Field = field.Name, Operator = FilterOperator.IsEmpty });
            else if (!query.Unattended && !Suits(field, condition.Value)) return none;
            else filter.Conditions.Add(Compare(field, condition.Comparison == DataComparison.Greater ? FilterOperator.Greater : FilterOperator.Equal, condition.Value));
        }
        if (query.OneOf is { } wanted)
        {
            var field = Field(wanted.Column);
            var any = new FilterGroup { Logic = FilterLogic.Or };
            any.Conditions.AddRange(wanted.Values.Where(v => Suits(field, v)).Select(v => Compare(field, FilterOperator.Equal, v)));
            if (any.Conditions.Count == 0) return none;
            filter.Groups.Add(any);
        }
        var searched = query.SearchColumns is { } named ? [.. named.Select(Field).Distinct()] : shown.Distinct().ToList();
        foreach (var word in (query.Search ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(5))
        {
            var any = new FilterGroup { Logic = FilterLogic.Or };
            foreach (var field in searched)
            {
                if (field.Type == DatabaseFieldType.Text) any.Conditions.Add(Compare(field, FilterOperator.Like, $"%{word}%"));
                else if (field.Type == DatabaseFieldType.Number && Suits(field, word)) any.Conditions.Add(Compare(field, FilterOperator.Equal, word));
            }
            if (any.Conditions.Count == 0) return none;
            filter.Groups.Add(any);
        }
        if (query.OrderBy is { } by) source.Sort = [new SortField { Field = Field(by).Name, Descending = query.Descending }];
        var key = query.KeyColumn is { } keyColumn ? Field(keyColumn) : null;
        if (filter.Conditions.Count + filter.Groups.Count > 0) source.Filter = filter;
        source.Tables = [new DatabaseTable { Name = table ?? "", Fields = fields }];

        var (records, keys) = key is not null && DatabaseConnector.IsSql(source.Kind) ? ReadWithKeys(source, context, values, limit, key, ct) : (DatabaseReader.Read(source, context, values, limit, ct), null);
        // In einer Datei ist jeder Wert schon Text.
        if (key is not null && keys is null) keys = [.. Enumerable.Range(0, records.Count).Select(row => records.Value(row, records.IndexOf(key.Name)))];
        var places = shown.Select(f => records.IndexOf(f.Name)).ToList();
        var rows = Enumerable.Range(0, records.Count).Select(row => (IReadOnlyList<string?>)[.. places.Select(p => records.Value(row, p))]);
        if (query.Distinct) rows = rows.DistinctBy(r => string.Join('\u001f', r.Select(v => v ?? "\u0000")), StringComparer.Ordinal);
        var result = rows.Take(query.Limit + 1).ToList();
        return new DataRows(columns, [.. result.Take(query.Limit)], result.Count > query.Limit || (query.Distinct && records.Count >= limit)) { Keys = keys is null ? null : [.. keys.Take(query.Limit)] };

        DatabaseField Field(string column) => byColumn.TryGetValue(column, out var field) ? field : Add(Column(known, column, query.Table ?? ""));

        // Eigene Feldnamen: Spalten dürfen Zeichen enthalten, die Platzhalter wären, und in einer Ansicht zweimal gleich heißen.
        DatabaseField Add(DatabaseField field)
        {
            var own = new DatabaseField { Name = $"c{fields.Count}", Column = field.Column ?? field.Name, Type = field.Type, NativeType = field.NativeType, DateFormat = field.DateFormat };
            fields.Add(own);
            byColumn.TryAdd(own.Column, own);
            return own;
        }

        // Der Wert steht nie in der Bedingung selbst: Dort gälten geschweifte Klammern als Feld.
        FilterCondition Compare(DatabaseField field, FilterOperator comparison, string value)
        {
            var name = $"v{values.Count}";
            values[name] = value;
            return new FilterCondition { Field = field.Name, Operator = comparison, Value = $"{{{name}}}" };
        }

        bool Suits(DatabaseField field, string value) => field.Type switch
        {
            DatabaseFieldType.Number => RecordFilter.TryNumber(value, context.Culture, out _),
            DatabaseFieldType.Date => RecordFilter.TryDate(value, field.DateFormat, context.Culture, out _),
            DatabaseFieldType.Boolean => RecordFilter.TryBoolean(value, out _),
            _ => true,
        };
    }

    public async Task<int> CountAsync(string connectionId, string table, IReadOnlyDictionary<string, string> key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Count == 0) throw new ArgumentException("Ohne Schlüssel zählte das die ganze Tabelle.", nameof(key));
        var (definition, replace) = await DefinitionAsync(connectionId, ct);
        if (!IsWritable(definition.Row.Kind)) throw VariablesErrors.WritesNotAllowed.With(("name", definition.Row.Name));
        return await ProbeAsync(definition, replace, 1, (source, context, token) =>
        {
            var fields = DatabaseReader.Fields(source, table, context, new Dictionary<string, string>(), token);
            using var connection = DatabaseConnector.Open(source, context, token);
            using var statement = new Statement(connection, source, context, fields, table);
            return statement.Count(key, token);
        }, ct, _transfers);
    }

    /// <summary>Wie <see cref="DatabaseReader.Read"/>, dazu die Schlüssel, bevor sie zu lesbarem Text gekürzt werden.</summary>
    private static (RecordSet Records, IReadOnlyList<string?> Keys) ReadWithKeys(DatabaseSource source, DatabaseContext context, Dictionary<string, string> values, int limit, DatabaseField key, CancellationToken ct)
    {
        DatabaseConnector.CheckQuery(source, context);
        using var connection = DatabaseConnector.Open(source, context, ct);
        var query = SqlQueryBuilder.Build(source, DatabaseConnector.DialectOf(source, connection), values, limit, context.Culture);
        using var command = connection.CreateCommand();
        command.CommandText = query.Text;
        command.CommandTimeout = Seconds(source, context);
        foreach (var value in query.Parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = parameter is OdbcParameter ? "?" : value.Name;
            parameter.Value = value.Value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
        // Die Felder stehen in der Reihenfolge der Abfrage; auch zwei gleichnamige Spalten kommen so nicht durcheinander.
        var fields = source.Tables[0].Fields;
        var at = fields.IndexOf(key);
        return Run(command, ct, () =>
        {
            using var reader = command.ExecuteReader();
            var rows = new List<string?[]>();
            var keys = new List<string?>();
            while (rows.Count < limit && reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var row = new string?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++)
                {
                    if (reader.IsDBNull(i))
                    {
                        if (i == at) keys.Add(null);
                        continue;
                    }
                    var value = reader.GetValue(i);
                    row[i] = DatabaseConnector.ValueText(value, i < fields.Count ? fields[i] : null, context.Culture);
                    if (i == at) keys.Add(ExactText(value));
                }
                rows.Add(row);
            }
            return (new RecordSet([.. fields.Select(f => f.Name)], rows), (IReadOnlyList<string?>)keys);
        });
    }

    public async Task<int> WriteAsync(string connectionId, DataWrite write, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (write.Kind != DataWriteKind.Insert && write.Key.Count == 0) throw new ArgumentException("Ändern und Löschen brauchen einen Schlüssel.", nameof(write));
        if (write.Kind != DataWriteKind.Delete && write.Values.Count == 0) throw new ArgumentException("Es gibt nichts zu schreiben.", nameof(write));
        var (definition, replace) = await DefinitionAsync(connectionId, ct);
        // Dateien der Ablage liest der Server aus einer Kopie; eine Änderung ginge dort verloren.
        if (!definition.Row.AllowWrites || !IsWritable(definition.Row.Kind)) throw VariablesErrors.WritesNotAllowed.With(("name", definition.Row.Name));
        return await ProbeAsync(definition, replace, 1, (source, context, token) =>
        {
            var fields = DatabaseReader.Fields(source, write.Table, context, new Dictionary<string, string>(), token);
            using var connection = DatabaseConnector.Open(source, context, token, writable: true);
            using var statement = new Statement(connection, source, context, fields, write.Table);
            if (write.Single && statement.Count(write.Key, token) is not 1 and var found) return found;
            // Ein Auslöser der Datenbank kann die gemeldete Zahl verändern; gezählt ist schon, was getroffen wird.
            var changed = statement.Execute(write, token);
            return write.Single ? 1 : changed;
        }, ct, _transfers);
    }

    private static int Seconds(DatabaseSource source, DatabaseContext context) => source.Connection?.TimeoutSeconds ?? (int)context.CommandTimeout.TotalSeconds;

    /// <summary>Führt einen Befehl aus und übersetzt Fehler des Treibers; ein Abbruch beendet auch den Befehl auf dem Server.</summary>
    private static T Run<T>(DbCommand command, CancellationToken ct, Func<T> run)
    {
        using var registration = ct.Register(() =>
        {
            try
            {
                command.Cancel();
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException)
            {
                // Der Befehl war schon fertig.
            }
        });
        try
        {
            return run();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException && ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new DatabaseException(ex.InnerException is TimeoutException ? DatabaseErrorKind.Timeout : DatabaseErrorKind.Invalid, ex.Message, ex);
        }
    }

    /// <summary>Baut Anweisungen für eine Tabelle; Werte gehen nur als Parameter hinaus.</summary>
    private sealed class Statement(DbConnection connection, DatabaseSource source, DatabaseContext context, IReadOnlyList<DatabaseField> fields, string table) : IDisposable
    {
        private readonly SqlDialect _dialect = DatabaseConnector.DialectOf(source, connection);
        private DbCommand _command = connection.CreateCommand();

        /// <summary>Zeilen mit diesem Schlüssel.</summary>
        public int Count(IReadOnlyDictionary<string, string> key, CancellationToken ct)
        {
            Begin();
            _command.CommandText = $"SELECT COUNT(*) FROM {_dialect.Quote(table)} WHERE {Where(key)}";
            return Run(_command, ct, () => Convert.ToInt32(_command.ExecuteScalar(), CultureInfo.InvariantCulture));
        }

        public int Execute(DataWrite write, CancellationToken ct)
        {
            Begin();
            var target = _dialect.Quote(table);
            // Die Parameter entstehen in der Reihenfolge, in der sie im Text stehen; ODBC kennt keine Namen.
            _command.CommandText = write.Kind switch
            {
                DataWriteKind.Insert => $"INSERT INTO {target} ({string.Join(", ", write.Values.Keys.Select(Name))}) VALUES ({string.Join(", ", write.Values.Select(v => Parameter(v.Key, v.Value)))})",
                DataWriteKind.Update => $"UPDATE {target} SET {string.Join(", ", write.Values.Select(v => $"{Name(v.Key)} = {Parameter(v.Key, v.Value)}"))} WHERE {Where(write.Key)}",
                _ => $"DELETE FROM {target} WHERE {Where(write.Key)}",
            };
            return Run(_command, ct, _command.ExecuteNonQuery);
        }

        public void Dispose() => _command.Dispose();

        private void Begin()
        {
            _command.Dispose();
            _command = connection.CreateCommand();
            _command.CommandTimeout = Seconds(source, context);
        }

        private string Where(IReadOnlyDictionary<string, string> key) => string.Join(" AND ", key.Select(k => $"{Name(k.Key)} = {Parameter(k.Key, k.Value)}"));

        private string Name(string column) => _dialect.Quote(Column(fields, column, table) is var field ? field.Column ?? field.Name : column);

        private string Parameter(string column, string value)
        {
            var field = Column(fields, column, table);
            var parameter = _command.CreateParameter();
            var name = $"p{_command.Parameters.Count.ToString(CultureInfo.InvariantCulture)}";
            parameter.ParameterName = parameter is OdbcParameter ? "?" : name;
            parameter.Value = Typed(field, value) ?? DBNull.Value;
            // Der übliche Typ für einen Zeitpunkt rundet auf drei Millisekunden und fände eine genauere Spalte nicht wieder.
            if (field.NativeType is "datetime2" && parameter.Value is DateTime) parameter.DbType = DbType.DateTime2;
            // PostgreSQL wandelt Text nicht von selbst um; ohne Typ liest es ihn wie ein Literal und kennt damit jeden Spaltentyp.
            if (parameter is NpgsqlParameter { Value: not (DBNull or byte[]) } npgsql)
            {
                npgsql.Value = value.Trim() is { Length: > 0 } trimmed && field.Type != DatabaseFieldType.Text ? trimmed : value;
                npgsql.NpgsqlDbType = NpgsqlDbType.Unknown;
            }
            _command.Parameters.Add(parameter);
            return _dialect.NamedParameters ? _dialect.ParameterPrefix + name : "?";
        }
    }

    /// <summary>In Dateien der Ablage wird nie geschrieben.</summary>
    private static bool IsWritable(string kind) => Kinds.FirstOrDefault(k => EnumText.Of(k.Kind) == kind) is { Source: not "file" };

    private Task<(Definition Definition, ConnectionReplacements Replace)> DefinitionAsync(string id, CancellationToken ct) => db.SnapshotAsync(async r =>
    {
        var row = await r.FirstAsync<Row>("SELECT * FROM variables_connections WHERE id = @id AND enabled = 1", new { id }) ?? throw VariablesErrors.ConnectionUnknown.With(("name", id));
        return (new Definition(row, Active(row, await TargetsAsync(r, id), await EnvironmentAsync(r))), await replacements.ForConnectionsAsync(r));
    }, ct);

    private static DatabaseField Column(IReadOnlyList<DatabaseField> fields, string column, string table) =>
        fields.FirstOrDefault(f => (f.Column ?? f.Name).Equals(column, StringComparison.OrdinalIgnoreCase)) ?? throw VariablesErrors.ColumnMissing.With(("table", table), ("column", column));

    /// <summary>
    /// Wert ohne Verlust als Text, unabhängig von Sprache und Zeitzone: Zeitpunkte nach ISO 8601 mit allen Nachkommastellen, Kommazahlen so, dass
    /// dieselbe Zahl wieder herauskommt. <see cref="Typed"/> liest ihn zurück.
    /// </summary>
    internal static string ExactText(object value) => value switch
    {
        DateTime time => time.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture),
        DateTimeOffset time => time.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly time => time.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        // Eine Datenbank vergleicht einfache Genauigkeit als doppelte; 0,1 wäre dort eine andere Zahl.
        float number => ((double)number).ToString("R", CultureInfo.InvariantCulture),
        _ => DatabaseConnector.ValueText(value, null, CultureInfo.InvariantCulture),
    };

    private static object? Typed(DatabaseField field, string value)
    {
        if (field.Type == DatabaseFieldType.Text) return value;
        var text = value.Trim();
        if (text.Length == 0) return null;
        return field.Type switch
        {
            // Eine Kommazahl des Servers ist binär; als Dezimalzahl ginge der letzte Rest verloren.
            DatabaseFieldType.Number when IsBinaryFloat(field) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var binary) => binary,
            DatabaseFieldType.Number when RecordFilter.TryNumber(text, CultureInfo.InvariantCulture, out var number) => number,
            DatabaseFieldType.Date when field.NativeType is "datetimeoffset" && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var moment) => moment,
            DatabaseFieldType.Date when RecordFilter.TryDate(text, null, CultureInfo.InvariantCulture, out var date) => date,
            DatabaseFieldType.Boolean when RecordFilter.TryBoolean(text, out var flag) => flag,
            DatabaseFieldType.Binary when Bytes(text) is { } bytes => bytes,
            _ => throw VariablesErrors.ColumnValue.With(("column", field.Column ?? field.Name), ("value", text.Length > 100 ? text[..100] + "…" : text)),
        };
    }

    private static bool IsBinaryFloat(DatabaseField field) => field.NativeType?.ToLowerInvariant() is "float" or "real" or "double" or "double precision";

    private static byte[]? Bytes(string base64)
    {
        var bytes = new byte[base64.Length];
        return Convert.TryFromBase64String(base64, bytes, out var length) ? bytes[..length] : null;
    }
}
