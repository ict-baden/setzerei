// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using Plakette.Core.Data;
using Setzerei.Core.Approval;
using Setzerei.Core.Audit;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using Setzerei.Core.WebApps;

namespace Setzerei.Core.Exchange;

/// <summary>
/// Zeigt einem Partner, was hier freigegeben ist: nur lesend, nur die eingestellten Ordner, nur veröffentlichte Fassungen. Entwürfe, gelöschte
/// Dateien, Kennwörter und Schlüssel kommen nicht vor.
/// </summary>
internal sealed class FeedService(Db db, LibraryTrees trees, ExchangeInstance instance, ISettings settings, IContentStore contents, ConnectionService connections, IAccessFactory accounts, IAuditLog audit, Clock clock)
{
    /// <summary>Fassung des Abgleichs. Erhöhen, sobald ein älteres Ziel den Inhalt falsch verstünde.</summary>
    public const int Format = 1;

    private const int MaxApprovals = 50;
    private const int MaxVia = 64;

    public async Task<FeedHello> HelloAsync(PartnerRow partner, CancellationToken ct = default)
    {
        var general = await settings.GetAsync<GeneralSettings>(ct);
        return new FeedHello
        {
            Format = Format, Instance = await instance.IdAsync(ct), Name = general.InstanceName, Environment = new ServerEnvironment(general.EnvironmentKind, general.EnvironmentName, general.EnvironmentColor),
            Version = ProductInfo.Version, Partner = partner.Name, Parts = partner.PartsOrNone,
        };
    }

    public async Task<FeedManifest> ManifestAsync(PartnerRow partner, CancellationToken ct = default)
    {
        var hello = await HelloAsync(partner, ct);
        var manifest = await db.SnapshotAsync(async r =>
        {
            var tree = await trees.GetAsync(r);
            var shown = Shown(tree, partner);
            var files = await FilesAsync(r, tree, shown);
            return new FeedManifest { Source = hello, At = clock.Now, Folders = Folders(tree, partner, shown), Files = files, Withdrawn = await WithdrawnAsync(r, tree, shown), Objects = await ObjectsAsync(r, tree, partner, shown) };
        }, ct);
        await db.WriteAsync(async tx =>
        {
            // Nach dem Lesen und jedes Mal: Bis hierhin kann der Partner jede freigegebene Fassung kennen (OfferedRevisionUse).
            await tx.ExecuteAsync("UPDATE exchange_partners SET last_used_at = @now WHERE id = @Id", new { now = clock.UnixMs, partner.Id });
            await audit.AppendAsync(tx, Actor.System(partner.Name), new AuditEntry("exchange", "feed.read") { Target = new AuditTarget("partner", partner.Id, partner.Name), Details = new { files = manifest.Files.Count, objects = manifest.Objects.Count } });
        }, ct);
        return manifest;
    }

    /// <summary>Inhalt einer gezeigten Fassung. Eine Prüfsumme allein öffnet nichts, was der Schlüssel nicht zeigt.</summary>
    public async Task<byte[]> ContentAsync(PartnerRow partner, string sha256, CancellationToken ct = default)
    {
        if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigitLower)) throw ExchangeErrors.NotOffered.Error();
        var offered = await db.ReadAsync(async r =>
        {
            var shown = Shown(await trees.GetAsync(r), partner);
            var places = await r.QueryAsync<PlaceRow>("SELECT f.folder_id FROM library_revisions v JOIN library_files f ON f.published_id = v.id WHERE v.content_sha256 = @sha256 AND f.trash_id IS NULL", new { sha256 });
            return places.Any(p => shown is null || (p.FolderId is not null && shown.Contains(p.FolderId)));
        }, ct);
        return (offered ? await contents.GetAsync(sha256, ct) : null) ?? throw ExchangeErrors.NotOffered.Error();
    }

    /// <summary>Gezeigte Ordner mit allem darunter; <c>null</c> = alle, auch die Wurzel.</summary>
    private static HashSet<string>? Shown(LibraryTree tree, PartnerRow partner) =>
        partner.FolderIds is { } ids ? [.. ids.SelectMany(tree.Down).Select(n => n.Id)] : null;

    private static List<FeedFolder> Folders(LibraryTree tree, PartnerRow partner, HashSet<string>? shown)
    {
        var ways = shown is null ? [] : (partner.FolderIds ?? []).SelectMany(id => tree.Up(id)).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var result = new List<FeedFolder>();
        Add(null);
        return result;

        void Add(string? parent)
        {
            foreach (var node in tree.Children(parent))
            {
                var full = shown?.Contains(node.Id) != false;
                if (!full && !ways.Contains(node.Id)) continue;
                result.Add(new FeedFolder { Id = node.Id, ParentId = node.ParentId, Name = node.Name, Description = full ? node.Description : null, Passage = !full });
                Add(node.Id);
            }
        }
    }

    private static async Task<IReadOnlyList<FeedFile>> FilesAsync(DbSession session, LibraryTree tree, HashSet<string>? shown)
    {
        var where = shown is null ? "" : " AND f.folder_id {IN folders}";
        var args = new { folders = JsonList.Of(shown ?? []) };
        var rows = await session.QueryAsync<FileFeedRow>(
            $"""
            SELECT f.id, f.folder_id, f.name, f.kind, f.description, f.retired, v.id AS revision_id, v.major, v.minor, v.content_sha256, v.size, v.comment, v.created_at, v.created_by, v.published_at, v.published_by,
                o.instance, o.source_name, o.author, o.authored_at, o.publisher, o.published_at AS origin_published_at, o.approvals, o.via
            FROM library_files f JOIN library_revisions v ON v.id = f.published_id LEFT JOIN exchange_origins o ON o.revision_id = v.id
            WHERE f.trash_id IS NULL{where} ORDER BY f.id
            """, args);
        // Dateien in einem Ordner, der selbst im Papierkorb liegt, tragen keinen eigenen Vermerk.
        rows = [.. rows.Where(f => f.FolderId is null || tree.Find(f.FolderId) is not null)];
        var tags = (await session.QueryAsync<TagRow>($"SELECT t.target_id, t.name FROM library_tags t JOIN library_files f ON f.id = t.target_id WHERE t.target_kind = 'file' AND f.published_id IS NOT NULL{where} ORDER BY t.name_key", args)).ToLookup(t => t.TargetId, t => t.Name);
        var steps = (await session.QueryAsync<StepRow>(
            $"""
            SELECT e.revision_id, e.at, e.actor, e.workflow, e.workflow_text, e.to_name, e.to_text, e.to_status, e.comment, e.signature
            FROM approval_events e JOIN library_files f ON f.published_id = e.revision_id WHERE e.kind = 'changed' AND f.trash_id IS NULL{where} ORDER BY e.at, e.id
            """, args)).ToLookup(s => s.RevisionId);
        return
        [
            .. rows.Select(f =>
            {
                var earlier = f.Approvals is null ? [] : (SetzereiJson.Read<List<OriginApproval>>(f.Approvals) ?? []).Select(a => a with { Server = a.Server ?? f.SourceName });
                return new FeedFile
                {
                    Id = f.Id, FolderId = f.FolderId, Name = f.Name, Kind = EnumText.Parse<LibraryFileKind>(f.Kind), Description = f.Description, Tags = [.. tags[f.Id]], Retired = f.Retired,
                    Revision = new FeedRevision
                    {
                        Id = f.RevisionId, Number = RevisionRow.Format(f.Major, f.Minor), Sha256 = f.ContentSha256, Size = f.Size, Comment = f.Comment,
                        Author = f.Author ?? NameOf(f.CreatedBy), AuthoredAt = f.AuthoredAt ?? f.CreatedAt, Publisher = NameOf(f.PublishedBy) is { } by && f.Instance is null ? by : f.Publisher ?? NameOf(f.PublishedBy),
                        PublishedAt = f.PublishedAt, Via = f.Instance is null ? [] : ChainOf(f.Via, f.Instance),
                        Approvals = [.. earlier.Concat(steps[f.RevisionId].Select(ApprovalOf)).TakeLast(MaxApprovals)],
                    },
                };
            }),
        ];

        static OriginApproval ApprovalOf(StepRow s) => new()
        {
            At = s.At, By = NameOf(s.Actor), Workflow = s.Workflow is null ? null : new HistoryName(s.Workflow, s.WorkflowText), Step = s.ToName is null ? null : new HistoryName(s.ToName, s.ToText),
            Status = EnumText.TryParse<ApprovalStatus>(s.ToStatus, out var status) ? status : null, Comment = s.Comment, Signed = s.Signature is not null,
        };
    }

    /// <summary>
    /// Weg einer Fassung: was ihre Quelle schon nannte, und die Quelle selbst. Ein Server reicht so auch weiter, was über mehrere andere kam; der
    /// erste erkennt seine eigene Fassung auf jedem Umweg.
    /// </summary>
    private static IReadOnlyList<string> ChainOf(string? earlier, string from) => [.. SetzereiJson.ReadList(earlier).Append(from).Where(Ids.IsValid).Distinct(StringComparer.Ordinal).Take(MaxVia)];

    /// <summary>Dateien, die schon einmal freigegeben waren und es nicht mehr sind.</summary>
    private static async Task<IReadOnlyList<FeedWithdrawal>> WithdrawnAsync(DbSession session, LibraryTree tree, HashSet<string>? shown)
    {
        const string once = "f.trash_id IS NULL AND f.published_id IS NULL AND EXISTS (SELECT 1 FROM library_revisions v WHERE v.file_id = f.id AND v.published_at IS NOT NULL)";
        var where = shown is null ? once : once + " AND f.folder_id {IN folders}";
        var args = new { folders = JsonList.Of(shown ?? []) };
        var files = await session.QueryAsync<PlaceRow>($"SELECT f.id, f.folder_id FROM library_files f WHERE {where} ORDER BY f.id", args);
        var steps = (await session.QueryAsync<StepRow>($"SELECT e.file_id, e.revision_id, e.at, e.actor, e.to_status, e.comment FROM approval_events e JOIN library_files f ON f.id = e.file_id WHERE e.kind IN ('changed', 'adopted', 'restarted', 'moved') AND {where} ORDER BY e.at, e.id", args)).ToLookup(s => s.FileId);
        return [.. files.Where(f => f.FolderId is null || tree.Find(f.FolderId) is not null).Select(f => LastOf(f.Id, steps[f.Id]))];

        // Zurückgenommen hat sie der erste Schritt nach der letzten Freigabe.
        static FeedWithdrawal LastOf(string id, IEnumerable<StepRow> steps)
        {
            StepRow? found = null;
            string? released = null;
            foreach (var step in steps)
            {
                if (EnumText.TryParse<ApprovalStatus>(step.ToStatus, out var status) && status == ApprovalStatus.Published) (released, found) = (step.RevisionId, null);
                else if (released == step.RevisionId) found ??= step;
            }
            return new FeedWithdrawal { Id = id, Reason = found?.Comment, By = NameOf(found?.Actor), At = found?.At };
        }
    }

    private static string? NameOf(string? principal) => PrincipalRef.FromColumn(principal)?.Name is { Length: > 0 } name ? name : null;

    private async Task<IReadOnlyList<FeedObject>> ObjectsAsync(DbRead session, LibraryTree tree, PartnerRow partner, HashSet<string>? shown)
    {
        var parts = partner.PartsOrNone;
        var found = new List<(ExchangeKind Kind, string Id, string Name, string? Description, JsonNode Document, JsonNode? Compare)>();
        if (parts.Connections)
        {
            var access = accounts.System();
            foreach (var item in await connections.AllAsync(session, access)) found.Add((ExchangeKind.Connection, item.Id, item.Name, item.Description, Node(ConnectionDocument.Of(item)), null));
        }
        if (parts.Variables)
        {
            foreach (var (id, variable) in await GlobalVariableService.DefinitionsAsync(session))
            {
                var document = JsonNode.Parse(VariableFile.Write([variable]))!;
                var compare = document.DeepClone();
                (compare["variables"]?[0] as JsonObject)?.Remove("value"); // Ein weitergezählter Zähler ist keine neue Regel.
                found.Add((ExchangeKind.Variable, id, variable.Name, variable.Description, document, compare));
            }
        }
        if (parts.WebApps)
        {
            foreach (var app in await session.QueryAsync<ObjectRow>("SELECT id, name, description, published AS document FROM webapps_apps WHERE published IS NOT NULL ORDER BY name_key"))
                found.Add((ExchangeKind.WebApp, app.Id, app.Name, app.Description, Node(SetzereiJson.Read<WebAppDefinition>(app.Document) ?? new WebAppDefinition()), null));
        }
        if (parts.Automations)
        {
            foreach (var automation in await session.QueryAsync<ObjectRow>("SELECT id, name, description, active AS document FROM automation_automations WHERE active IS NOT NULL ORDER BY name_key"))
                found.Add((ExchangeKind.Automation, automation.Id, automation.Name, automation.Description, Node((SetzereiJson.Read<AutomationDefinition>(automation.Document) ?? new AutomationDefinition()) with { RunAs = null }), null));
        }
        var names = await NamesAsync(session, tree, partner, shown, [.. found.SelectMany(o => References.Candidates(o.Document)).Distinct()]);
        var result = new List<FeedObject>();
        foreach (var o in found)
        {
            // Prüfsumme und Verweise gelten dem vollständigen Aufbau; danach verlieren Pfade außerhalb der gezeigten Ordner ihren Weg.
            var hash = SecretKeys.Hash($"{o.Name}\n{o.Description}\n{(o.Compare ?? o.Document).ToJsonString(SetzereiJson.Column)}");
            FeedUse[] uses = [.. References.Candidates(o.Document).Select(names.GetValueOrDefault).OfType<FeedUse>()];
            if (shown is not null)
            {
                References.Replace(o.Document, (text, place) =>
                    place != ReferencePlace.TemplatePath ? null : names.GetValueOrDefault((text, place)) is { } use && use.Name.Contains('/', StringComparison.Ordinal) ? null : Leaf(text));
            }
            result.Add(new FeedObject { Kind = o.Kind, Id = o.Id, Name = o.Name, Description = o.Description, Document = JsonSerializer.SerializeToElement(o.Document, SetzereiJson.Column), Hash = hash, Uses = uses });
        }
        return result;

        static JsonNode Node<T>(T value) => JsonSerializer.SerializeToNode(value, SetzereiJson.Column)!;
    }

    private static string Leaf(string path) => path.Replace('\\', '/').TrimEnd('/').Split('/')[^1];

    /// <summary>
    /// Namen zu den Verweisen; was nichts Bekanntes ist, ist keiner. Zu Dateien und Ordnern, die der Partner nicht sieht, erfährt er nur den Namen
    /// und nicht, wo sie liegen: Auch Ordnernamen können verraten, für wen hier gearbeitet wird.
    /// </summary>
    private static async Task<IReadOnlyDictionary<(string, ReferencePlace), FeedUse>> NamesAsync(DbSession session, LibraryTree tree, PartnerRow partner, HashSet<string>? shown, IReadOnlyList<(string Text, ReferencePlace Place)> candidates)
    {
        var result = new Dictionary<(string, ReferencePlace), FeedUse>();
        var ways = (partner.FolderIds ?? []).SelectMany(id => tree.Up(id)).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var ids = JsonList.Of(candidates.Where(c => c.Place == ReferencePlace.Id).Select(c => c.Text));
        foreach (var file in await session.QueryAsync<FileRow>("SELECT * FROM library_files WHERE id {IN ids} AND trash_id IS NULL", new { ids })) Add(file.Id, UseOf(file));
        foreach (var (id, _) in candidates.Where(c => c.Place == ReferencePlace.Id)) if (tree.Find(id) is { } node) Add(id, new FeedUse(ExchangeReferenceKind.Folder, id, shown is null || shown.Contains(id) || ways.Contains(id) ? tree.PathOf(id) : node.Name));
        foreach (var (kind, table) in new[]
        {
            (ExchangeReferenceKind.Printer, "printers"), (ExchangeReferenceKind.PrinterGroup, "printer_groups"), (ExchangeReferenceKind.Connection, "variables_connections"), (ExchangeReferenceKind.Replacement, "variables_replacements"),
            (ExchangeReferenceKind.Webhook, "webhooks"),
        })
        {
            foreach (var row in await session.QueryAsync<NamedRef>($"SELECT id, name FROM {table} WHERE id {{IN ids}}", new { ids })) Add(row.Id, new FeedUse(kind, row.Id, row.Name));
        }
        var printers = candidates.Where(c => c.Place == ReferencePlace.PrinterName).ToLookup(c => NameKey.Of(c.Text), c => c.Text);
        foreach (var row in await session.QueryAsync<NamedRef>("SELECT id, name FROM printers WHERE name_key {IN keys}", new { keys = JsonList.Of(printers.Select(p => p.Key)) }))
            foreach (var text in printers[NameKey.Of(row.Name)]) result[(text, ReferencePlace.PrinterName)] = new FeedUse(ExchangeReferenceKind.Printer, row.Id, row.Name);
        var templates = candidates.Where(c => c.Place == ReferencePlace.TemplatePath).Select(c => c.Text).ToList();
        if (templates.Count == 0) return result;
        var byName = await session.QueryAsync<FileRow>("SELECT * FROM library_files WHERE trash_id IS NULL AND name_key {IN keys}", new { keys = JsonList.Of(templates.SelectMany(LeafKeys).Distinct()) });
        foreach (var text in templates)
        {
            var wanted = NameKey.Of(text.Trim('/').Replace('\\', '/'));
            var file = byName.FirstOrDefault(f => NameKey.Of(tree.PathOf(f.FolderId, f.Name)) is var path && (path == wanted || path == wanted + ".plakette"));
            if (file is not null) result[(text, ReferencePlace.TemplatePath)] = UseOf(file);
        }
        return result;

        FeedUse UseOf(FileRow file) => new(ExchangeReferenceKind.File, file.Id, shown is null || file.FolderId is { } folder && shown.Contains(folder) ? tree.PathOf(file.FolderId, file.Name) : file.Name);

        void Add(string id, FeedUse use) => result.TryAdd((id, ReferencePlace.Id), use);

        static IEnumerable<string> LeafKeys(string path)
        {
            var leaf = NameKey.Of(path.Replace('\\', '/').Split('/')[^1]);
            return [leaf, leaf + ".plakette"];
        }
    }

    private sealed class PlaceRow
    {
        public string Id { get; set; } = "";
        public string? FolderId { get; set; }
    }

    private sealed class TagRow
    {
        public string TargetId { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class ObjectRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string Document { get; set; } = "";
    }

    private sealed class StepRow
    {
        public string FileId { get; set; } = "";
        public string RevisionId { get; set; } = "";
        public DateTimeOffset At { get; set; }
        public string? Actor { get; set; }
        public string? Workflow { get; set; }
        public string? WorkflowText { get; set; }
        public string? ToName { get; set; }
        public string? ToText { get; set; }
        public string? ToStatus { get; set; }
        public string? Comment { get; set; }
        public string? Signature { get; set; }
    }

    private sealed class FileFeedRow
    {
        public string Id { get; set; } = "";
        public string? FolderId { get; set; }
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "";
        public string? Description { get; set; }
        public bool Retired { get; set; }
        public string RevisionId { get; set; } = "";
        public int Major { get; set; }
        public int Minor { get; set; }
        public string ContentSha256 { get; set; } = "";
        public long Size { get; set; }
        public string? Comment { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTimeOffset? PublishedAt { get; set; }
        public string? PublishedBy { get; set; }
        public string? Instance { get; set; }
        public string? SourceName { get; set; }
        public string? Author { get; set; }
        public DateTimeOffset? AuthoredAt { get; set; }
        public string? Publisher { get; set; }
        public DateTimeOffset? OriginPublishedAt { get; set; }
        public string? Approvals { get; set; }
        public string? Via { get; set; }
    }
}
