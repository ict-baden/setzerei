// SPDX-License-Identifier: MIT
using System.Text;
using Plakette.Core.Data;
using Plakette.Core.Format;
using Plakette.Core.Model;
using Setzerei.Core.Approval;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Wofür ein Bericht entsteht.</summary>
public sealed record ReportInput
{
    /// <summary>Dateien.</summary>
    public IReadOnlyList<string>? FileIds { get; init; }

    /// <summary>Ordner mit allem darunter; <c>root</c> ist die ganze Ablage.</summary>
    public IReadOnlyList<string>? FolderIds { get; init; }

    /// <summary>Fassung, nur bei genau einer Datei; sonst gilt die neueste, die der Handelnde sehen darf.</summary>
    public string? Revision { get; init; }

    /// <summary>Mit Vorschaubild je Vorlage; dauert bei vielen entsprechend länger.</summary>
    public bool Previews { get; init; }
}

/// <summary>Text auf einem Etikett.</summary>
/// <param name="Name">Name des Objekts.</param>
/// <param name="Font">Schrift.</param>
/// <param name="Height">Schrifthöhe in mm.</param>
/// <param name="Content">Inhalt, mit Platzhaltern für Variablen.</param>
public sealed record ReportText(string? Name, string? Font, double Height, string Content);

/// <summary>Barcode auf einem Etikett.</summary>
/// <param name="Name">Name des Objekts.</param>
/// <param name="Type">Art, z. B. <c>Code128</c>.</param>
/// <param name="Content">Inhalt, mit Platzhaltern für Variablen.</param>
public sealed record ReportBarcode(string? Name, string Type, string Content);

/// <summary>Bild auf einem Etikett.</summary>
/// <param name="Name">Name des Objekts.</param>
/// <param name="Path">Pfad oder ursprünglicher Dateiname; <c>null</c>, wenn das Bild nur in der Vorlage steckt.</param>
public sealed record ReportImage(string? Name, string? Path);

/// <summary>Variable einer Vorlage.</summary>
/// <param name="Name">Name.</param>
/// <param name="Type"><c>prompt</c>, <c>counter</c>, <c>dateTime</c>, <c>constant</c>, <c>special</c> oder <c>global</c>.</param>
/// <param name="Description">Beschreibung.</param>
/// <param name="Default">Vorgabe oder fester Wert.</param>
/// <param name="Prompt">Frage beim Druck.</param>
public sealed record ReportVariable(string Name, string Type, string? Description, string? Default, string? Prompt);

/// <summary>Ein Etikett einer Vorlage.</summary>
public sealed record ReportLabel
{
    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Beschreibung in der Vorlage.</summary>
    public string? Description { get; init; }

    /// <summary>Breite in mm.</summary>
    public required double Width { get; init; }

    /// <summary>Höhe in mm.</summary>
    public required double Height { get; init; }

    /// <summary>Druckpunkte je Zoll.</summary>
    public required int Dpi { get; init; }

    /// <summary>Drucker, für den das Etikett gestaltet ist.</summary>
    public string? Printer { get; init; }

    /// <summary>Texte.</summary>
    public required IReadOnlyList<ReportText> Texts { get; init; }

    /// <summary>Barcodes.</summary>
    public required IReadOnlyList<ReportBarcode> Barcodes { get; init; }

    /// <summary>Bilder.</summary>
    public required IReadOnlyList<ReportImage> Images { get; init; }

    /// <summary>Variablen.</summary>
    public required IReadOnlyList<ReportVariable> Variables { get; init; }
}

/// <summary>Ein Schrittwechsel der Freigabe.</summary>
/// <param name="At">Wann.</param>
/// <param name="By">Wer.</param>
/// <param name="Revision">Fassung.</param>
/// <param name="From">Schritt davor.</param>
/// <param name="To">Schritt danach.</param>
/// <param name="Comment">Kommentar.</param>
public sealed record ReportStep(DateTimeOffset At, string? By, string Revision, string? From, string? To, string? Comment);

/// <summary>Bericht über eine Vorlage.</summary>
public sealed record TemplateReportItem
{
    /// <summary>Kennung der Datei.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Pfad.</summary>
    public required string Path { get; init; }

    /// <summary>Beschreibung in der Ablage.</summary>
    public string? Description { get; init; }

    /// <summary>Stichwörter.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Nummer der Fassung.</summary>
    public required string Revision { get; init; }

    /// <summary>Wer sie abgelegt hat.</summary>
    public string? CheckedInBy { get; init; }

    /// <summary>Wann.</summary>
    public required DateTimeOffset CheckedInAt { get; init; }

    /// <summary>Kommentar dazu.</summary>
    public string? Comment { get; init; }

    /// <summary>Wer die Datei zuletzt geändert hat, auch Name und Beschreibung.</summary>
    public string? UpdatedBy { get; init; }

    /// <summary>Schritt der Freigabe.</summary>
    public string? Step { get; init; }

    /// <summary>Die Fassung wird gedruckt.</summary>
    public required bool Published { get; init; }

    /// <summary>Außer Betrieb.</summary>
    public bool Retired { get; init; }

    /// <summary>Andere Vorlagen im selben Bericht mit genau demselben Aufbau.</summary>
    public IReadOnlyList<string> SameAs { get; init; } = [];

    /// <summary>Etiketten; leer, wenn sich die Vorlage nicht lesen lässt.</summary>
    public required IReadOnlyList<ReportLabel> Labels { get; init; }

    /// <summary>Schrittwechsel, neueste zuerst.</summary>
    public required IReadOnlyList<ReportStep> Steps { get; init; }

    /// <summary>Vorschau als PNG in Base64.</summary>
    public string? Preview { get; init; }
}

/// <summary>Berichte über Vorlagen: was auf ihnen steht, wer sie wann geändert hat und welche sich gleichen.</summary>
internal sealed class ReportService(Db db, LibraryTrees trees, FileReader reader, LibraryService library, InspectionService inspection, ApprovalService approval, ITexts texts)
{
    /// <summary>So viele Vorlagen fasst ein Bericht.</summary>
    public const int MaxFiles = 5000;

    /// <summary>So viele, wenn jede ein Bild bekommt.</summary>
    public const int MaxPreviews = 200;

    private const int PreviewSize = 480;

    /// <summary>Eine Vorlage im Bericht.</summary>
    internal sealed record PlannedReport(FileView File, RevisionRow Revision, string Path, IReadOnlyList<string> Tags, ApprovalState? State);

    /// <summary>
    /// Stellt zusammen, was in den Bericht kommt. Was der Handelnde nicht lesen darf, wirft bei ausdrücklich gewählten Dateien und fehlt in
    /// Ordnern; Dateien, die keine Vorlagen sind, fehlen dort ebenso.
    /// </summary>
    public Task<IReadOnlyList<PlannedReport>> PlanAsync(IAccess access, ReportInput input, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var (fileIds, folderIds) = ((input.FileIds ?? []).Distinct().ToList(), (input.FolderIds ?? []).Distinct().ToList());
        if (fileIds.Count + folderIds.Count == 0) throw CommonErrors.BadRequest.With(("name", "fileIds"));
        if (input.Revision is not null && (fileIds.Count != 1 || folderIds.Count > 0)) throw CommonErrors.BadRequest.With(("name", "revision"));
        var tree = await trees.GetAsync(r);
        var files = new List<FileView>();
        foreach (var id in fileIds)
        {
            var file = await FileReader.LoadAsync(r, access, id);
            access.RequireFolder(file.FolderId, FolderRight.Read);
            files.Add(file.FileKind == LibraryFileKind.Template ? file : throw LibraryErrors.NotATemplate.With(("name", file.Name)));
        }
        if (folderIds.Count > 0)
        {
            var all = folderIds.Contains("root");
            var within = folderIds.Where(id => id != "root").SelectMany(id =>
            {
                if (tree.Find(id) is null) throw CommonErrors.NotFound.Error();
                access.RequireFolder(id, FolderRight.Read);
                return tree.Down(id);
            }).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            var (visible, args) = FileReader.Visible(access);
            var (readable, ids) = access.Folders(FolderRight.Read).Sql("f.folder_id", "readable");
            args.Add("readable", ids);
            args.Add("within", JsonList.Of(within));
            args.Add("max", MaxFiles + 1);
            var known = fileIds.ToHashSet(StringComparer.Ordinal);
            var found = await r.QueryAsync<FileView>($"SELECT {FileView.Columns} FROM {FileView.From} WHERE f.kind = 'template' AND {visible} AND {readable}{(all ? "" : " AND f.folder_id {IN within}")} LIMIT @max", args);
            files.AddRange(found.Where(f => known.Add(f.Id)).OrderBy(f => NameKey.Fold(tree.PathOf(f.FolderId, f.Name)), StringComparer.Ordinal));
        }
        var max = input.Previews ? MaxPreviews : MaxFiles;
        if (files.Count > max) throw LibraryErrors.TooMuch.With(("max", max));
        var revisions = new List<RevisionRow>();
        foreach (var file in files) revisions.Add(await reader.RevisionAsync(r, access, file, input.Revision));
        var tags = await FileReader.TagsAsync(r, "file", files.Select(f => f.Id));
        var states = await reader.StatesAsync(r, [.. revisions.Select(v => v.Id)]);
        return (IReadOnlyList<PlannedReport>)[.. files.Select((f, i) => new PlannedReport(f, revisions[i], tree.PathOf(f.FolderId, f.Name), [.. tags[f.Id]], states.GetValueOrDefault(revisions[i].Id)))];
    }, ct);

    /// <summary>Liest die geplanten Vorlagen nacheinander; im Speicher liegt immer nur eine.</summary>
    public async IAsyncEnumerable<TemplateReportItem> ReadAsync(IAccess access, IReadOnlyList<PlannedReport> plan, bool previews, string language, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var same = plan.Where(p => p.Revision.TemplateHash is not null).ToLookup(p => p.Revision.TemplateHash!, p => p.Path);
        foreach (var item in plan)
        {
            var (file, revision) = (item.File, item.Revision);
            var drafts = access.HasFolder(file.FolderId, FolderRight.ReadDrafts);
            IReadOnlyList<ReportLabel> labels = [];
            string? preview = null;
            try
            {
                labels = LabelsOf(LabelFile.Deserialize(Encoding.UTF8.GetString(await library.ContentAsync(revision.ContentSha256, ct))));
                if (previews) preview = Convert.ToBase64String((await inspection.PreviewAsync(access, file.Id, revision.Id, null, PreviewSize, true, ct)).Png);
            }
            catch (Exception ex) when (ex is ApiException or System.Text.Json.JsonException or LabelFileException)
            {
                // Eine Vorlage ohne Bild oder aus einer neueren Fassung von Plakette hält den Bericht nicht auf.
            }
            yield return new TemplateReportItem
            {
                Id = file.Id, Name = file.Name, Path = item.Path, Description = file.Description, Tags = item.Tags, Revision = revision.Number, CheckedInBy = drafts ? PrincipalRef.FromColumn(revision.CreatedBy)?.Name : revision.PublishedBy is null ? null : PrincipalRef.FromColumn(revision.PublishedBy)?.Name,
                CheckedInAt = drafts ? revision.CreatedAt : revision.PublishedAt ?? revision.CreatedAt, Comment = drafts ? revision.Comment : null, UpdatedBy = drafts ? PrincipalRef.FromColumn(file.UpdatedBy)?.Name : null,
                Step = item.State is { } state ? Text(new HistoryName(state.StepName, state.StepNameKey)) : null, Published = revision.Id == file.PublishedId, Retired = file.Retired,
                SameAs = revision.TemplateHash is { } hash ? [.. same[hash].Where(p => p != item.Path)] : [], Labels = labels, Preview = preview,
                Steps = item.State is null ? [] : [.. (await approval.FileAsync(access, file.Id, ct)).History.Select(h => new ReportStep(h.At, h.By?.Name, h.Revision, Text(h.From), Text(h.To), h.Comment))],
            };
        }

        string? Text(HistoryName? name) => name is null ? null : name.NameKey is { } key ? texts.Get(language, key) : name.Name;
    }

    /// <summary>Beschreibt die Etiketten einer Vorlage.</summary>
    internal static IReadOnlyList<ReportLabel> LabelsOf(LabelDocument document) =>
    [
        .. document.Labels.Select(label =>
        {
            var items = ItemTree.All(label).Select(l => l.Item).ToList();
            return new ReportLabel
            {
                Name = label.Name, Description = Filled(label.Description), Width = Math.Round(label.Setup.WidthMm, 2), Height = Math.Round(label.Setup.HeightMm, 2), Dpi = label.Setup.Dpi, Printer = Filled(label.Setup.Printer?.PrinterName),
                Texts = [.. items.Select(TextOf).OfType<ReportText>()],
                Barcodes = [.. items.OfType<BarcodeItem>().Select(b => new ReportBarcode(Filled(b.Name), b.Symbology.ToString(), b.Content))],
                Images = [.. items.OfType<ImageItem>().Select(i => new ReportImage(Filled(i.Name), Filled(i.Path) ?? Filled(i.OriginalFileName)))],
                Variables = [.. label.Variables.OfType<Variable>().Select(v => new ReportVariable(v.Name, ContentIntake.TypeOf(v), Filled(v.Description), Filled(ContentIntake.DefaultOf(v)), Filled((v as PromptVariable)?.Prompt)))],
            };
        }),
    ];

    private static ReportText? TextOf(LabelItem item) => item switch
    {
        RichTextItem rich => new ReportText(Filled(rich.Name), Filled(string.Join(", ", rich.Paragraphs.SelectMany(p => p.Runs).Select(r => r.FontFamily).OfType<string>().Distinct())),
            rich.Paragraphs.SelectMany(p => p.Runs).Select(r => Math.Round(r.FontHeightMm, 2)).FirstOrDefault(), string.Join('\n', rich.Paragraphs.Select(p => string.Concat(p.Runs.Select(r => r.Text))))),
        TextItemBase text => new ReportText(Filled(text.Name), ContentIntake.FontOf(text), Math.Round(text.FontHeightMm, 2), text.Content),
        _ => null,
    };

    private static string? Filled(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
