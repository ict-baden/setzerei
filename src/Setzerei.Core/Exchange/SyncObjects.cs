// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using Plakette.Core.Data;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using Setzerei.Core.WebApps;
using DatabaseKind = Plakette.Core.Data.DatabaseKind;

namespace Setzerei.Core.Exchange;

/// <summary>Datenverbindung, wie sie zu einem anderen Server geht: ohne Kennwörter.</summary>
internal sealed record ConnectionDocument
{
    public DatabaseKind Kind { get; init; }
    public bool AllowQueries { get; init; }
    public bool AllowWrites { get; init; }
    public bool AllowUnencrypted { get; init; }
    public int? TimeoutSeconds { get; init; }
    public TextFileOptions? TextFile { get; init; }
    public IReadOnlyList<ConnectionTargetInput> Targets { get; init; } = [];

    public static ConnectionDocument Of(ConnectionItem item) => new()
    {
        Kind = item.Kind, AllowQueries = item.AllowQueries, AllowWrites = item.AllowWrites, AllowUnencrypted = item.AllowUnencrypted, TimeoutSeconds = item.TimeoutSeconds, TextFile = item.TextFile,
        Targets =
        [
            .. (item.Targets ?? []).Select(t => new ConnectionTargetInput
            {
                Environment = t.Environment, Server = t.Server, Port = t.Port, Database = t.Database, Dsn = t.Dsn, File = t.FileId ?? t.FilePath, Authentication = t.Authentication, UserName = t.UserName, Parameters = t.Parameters,
            }),
        ],
    };
}

/// <summary>Stand eines Gegenstands hier.</summary>
internal sealed record ObjectState(string Id, string Name, string Hash);

/// <summary>
/// Übernimmt Web-Anwendungen, Automatiken, Variablen und Verbindungen über die Dienste ihrer Module, samt dem Vermerk des Laufs in deren
/// Transaktion. Web-Anwendungen und Automatiken kommen als
/// Entwurf an: Wer sie hier einsetzt, sieht sie sich vorher an. Verbindungen kommen abgeschaltet, denn ihre Kennwörter gehen nicht mit.
/// </summary>
internal sealed class SyncObjects(Db db, WebAppService webApps, AutomationService automations, GlobalVariableService variables, ConnectionService connections)
{
    /// <summary>Was es hier von einer Art gibt, mit einer Prüfsumme über den Teil, den der Abgleich setzt.</summary>
    public static async Task<IReadOnlyList<ObjectState>> StatesAsync(DbSession session, ExchangeKind kind)
    {
        var sql = kind switch
        {
            ExchangeKind.WebApp => "SELECT id, name, description, draft AS document FROM webapps_apps",
            ExchangeKind.Automation => "SELECT id, name, description, draft AS document FROM automation_automations",
            ExchangeKind.Variable => "SELECT id, name, description, rules AS document FROM variables_globals",
            ExchangeKind.Connection => "SELECT id, name, description, '' AS document FROM variables_connections",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return [.. (await session.QueryAsync<Row>(sql)).Select(r => new ObjectState(r.Id, r.Name, SecretKeys.Hash($"{r.Description}\n{r.Document}")))];
    }

    /// <summary>Legt an oder ändert.</summary>
    /// <param name="access">Handelnder.</param>
    /// <param name="remote">Stand der Quelle.</param>
    /// <param name="localId">Gegenstand hier, der ersetzt wird; <c>null</c> = neu.</param>
    /// <param name="seen">Prüfsumme beim Vergleich.</param>
    /// <param name="resolved">Kennungen hier zu denen der Quelle.</param>
    /// <param name="paths">Pfade hier zu den Kennungen von Dateien.</param>
    /// <param name="record">Vermerkt Kennung und Prüfsumme des neuen Standes, in derselben Transaktion wie die Änderung.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task ApplyAsync(IAccess access, FeedObject remote, string? localId, string? seen, IReadOnlyDictionary<(ExchangeReferenceKind, string), string> resolved, IReadOnlyDictionary<string, string> paths, Func<DbTx, string, string, Task> record, CancellationToken ct)
    {
        if (localId is not null)
        {
            var now = await StateAsync(remote.Kind, localId, ct) ?? throw ExchangeErrors.ChangedMeanwhile.With(("name", remote.Name));
            if (seen is not null && now.Hash != seen) throw ExchangeErrors.ChangedMeanwhile.With(("name", remote.Name));
        }
        var document = JsonNode.Parse(remote.Document.GetRawText());
        var names = await NamesAsync(remote, resolved, ct);
        References.Replace(document, (text, place) => place switch
        {
            ReferencePlace.Id => remote.Uses.FirstOrDefault(u => u.Id == text) is { } use ? resolved.GetValueOrDefault((use.Kind, use.Id)) : null,
            ReferencePlace.PrinterName => remote.Uses.FirstOrDefault(u => u.Kind == ExchangeReferenceKind.Printer && NameKey.Of(u.Name) == NameKey.Of(text)) is { } use ? names.GetValueOrDefault(use.Id) : null,
            _ => remote.Uses.FirstOrDefault(u => u.Kind == ExchangeReferenceKind.File && SamePath(u.Name, text)) is { } use && resolved.TryGetValue((use.Kind, use.Id), out var id) ? paths.GetValueOrDefault(id) : null,
        });
        try
        {
            await (remote.Kind switch
            {
                ExchangeKind.WebApp => WebAppAsync(access, remote, localId, Read<WebAppDefinition>(document), DoneAsync, ct),
                ExchangeKind.Automation => AutomationAsync(access, remote, localId, Read<AutomationDefinition>(document) with { RunAs = null }, DoneAsync, ct),
                ExchangeKind.Variable => VariableAsync(access, remote, document!, DoneAsync, ct),
                _ => localId is null ? ConnectionAsync(access, remote, Read<ConnectionDocument>(document), DoneAsync, ct) : db.WriteAsync(tx => DoneAsync(tx, localId), ct),
            });
        }
        catch (ApiException ex) when (ex.Code == CommonErrors.NameTaken.Code)
        {
            throw ExchangeErrors.ObjectExists.With(("name", remote.Name));
        }

        async Task DoneAsync(DbTx tx, string id) => await record(tx, id, (await StatesAsync(tx, remote.Kind)).First(o => o.Id == id).Hash);
    }

    private async Task WebAppAsync(IAccess access, FeedObject remote, string? localId, WebAppDefinition definition, Func<DbTx, string, Task> record, CancellationToken ct)
    {
        var input = new WebAppInput { Name = remote.Name, Description = remote.Description, Draft = definition };
        if (localId is null) await webApps.CreateAsync(access, input, ct, record);
        else await webApps.UpdateAsync(access, localId, input, (await webApps.GetAsync(access, localId, ct)).Version, ct, record);
    }

    private async Task AutomationAsync(IAccess access, FeedObject remote, string? localId, AutomationDefinition definition, Func<DbTx, string, Task> record, CancellationToken ct)
    {
        if (localId is null)
        {
            await automations.CreateAsync(access, new AutomationInput { Name = remote.Name, Description = remote.Description, Definition = definition }, ct, record);
            return;
        }
        var here = await automations.GetAsync(access, localId, ct);
        // Das Konto, mit dem gedruckt wird, gehört zu diesem Server.
        await automations.UpdateAsync(access, localId, new AutomationInput { Name = remote.Name, Description = remote.Description, Definition = definition with { RunAs = here.Definition.RunAs } }, here.Version, ct, record);
    }

    private Task VariableAsync(IAccess access, FeedObject remote, JsonNode document, Func<DbTx, string, Task> record, CancellationToken ct) =>
        variables.ImportAsync(access, JsonSerializer.SerializeToUtf8Bytes(document), new ImportOptions { Preview = false, Overwrite = true, KeepValues = true }, ct, async (tx, result) =>
        {
            if (result.Items.FirstOrDefault(i => i.Action == "invalid") is { } invalid) throw new ApiException(CommonErrors.Invalid.Status, CommonErrors.Invalid.Code, CommonErrors.Invalid.Key) { Fields = invalid.Errors };
            await record(tx, await tx.FirstAsync<string>("SELECT id FROM variables_globals WHERE name_key = @key", new { key = NameKey.Of(remote.Name) }) ?? throw CommonErrors.NotFound.Error());
        });

    private Task ConnectionAsync(IAccess access, FeedObject remote, ConnectionDocument document, Func<DbTx, string, Task> record, CancellationToken ct) => connections.CreateAsync(access, new ConnectionInput
    {
        Name = remote.Name, Description = remote.Description, Kind = document.Kind, Enabled = false, AllowQueries = document.AllowQueries, AllowWrites = document.AllowWrites, AllowUnencrypted = document.AllowUnencrypted,
        TimeoutSeconds = document.TimeoutSeconds, TextFile = document.Kind == DatabaseKind.Csv ? document.TextFile : default(Optional<TextFileOptions?>), Targets = new Optional<IReadOnlyList<ConnectionTargetInput>>(document.Targets, true),
    }, ct, record);

    private async Task<ObjectState?> StateAsync(ExchangeKind kind, string id, CancellationToken ct) => (await db.ReadAsync(r => StatesAsync(r, kind), ct)).FirstOrDefault(o => o.Id == id);

    /// <summary>Namen der zugeordneten Drucker hier, je Kennung an der Quelle.</summary>
    private async Task<IReadOnlyDictionary<string, string>> NamesAsync(FeedObject remote, IReadOnlyDictionary<(ExchangeReferenceKind, string), string> resolved, CancellationToken ct)
    {
        var printers = remote.Uses.Where(u => u.Kind == ExchangeReferenceKind.Printer).DistinctBy(u => u.Id).ToDictionary(u => u.Id, u => resolved.GetValueOrDefault((u.Kind, u.Id)));
        var here = await db.ReadAsync(r => SyncMaps.NamesAsync(r, ExchangeReferenceKind.Printer, [.. printers.Values.OfType<string>()]), ct);
        return printers.Where(p => p.Value is not null && here.ContainsKey(p.Value)).ToDictionary(p => p.Key, p => here[p.Value!]);
    }

    private static bool SamePath(string path, string text)
    {
        var (a, b) = (NameKey.Of(path), NameKey.Of(text.Trim('/').Replace('\\', '/')));
        return a == b || a == b + ".plakette";
    }

    private static T Read<T>(JsonNode? document) where T : new() => document.Deserialize<T>(SetzereiJson.Column) ?? new T();

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string Document { get; set; } = "";
    }
}
