// SPDX-License-Identifier: MIT
using System.Text;
using Plakette.Core.Data;
using Plakette.Core.Format;
using Plakette.Core.Model;
using Plakette.Core.Production;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Library;

/// <summary>Geprüfter Inhalt, fertig zum Ablegen in einer Transaktion.</summary>
internal sealed record IntakeContent
{
    public required PreparedContent Prepared { get; init; }
    public string Sha256 => Prepared.Sha256;
    public required long Size { get; init; }
    public string? TemplateHash { get; init; }
    public required string Issues { get; init; }

    /// <summary>Fingerabdruck eigener Druckerbefehle, siehe <see cref="TemplateReport.PrinterCommands"/>.</summary>
    public string? PrinterCommands { get; init; }

    public ContentIndex? Index { get; init; }
}

/// <summary>Was die Suche von einer Vorlage kennt.</summary>
internal sealed record ContentIndex(double Width, double Height, IReadOnlyList<ContentHit> Entries)
{
    /// <summary>Fingerabdruck eigener Druckerbefehle.</summary>
    public string? PrinterCommands { get; init; }
}

/// <summary>Prüft hochgeladene Inhalte und legt sie samt Suchverzeichnis ab.</summary>
internal sealed class ContentIntake(TemplateGuard guard, IContentStore contents, ISettings settings, SetzereiOptions options)
{
    /// <summary>Stand des Suchverzeichnisses; erhöhen, wenn <see cref="Describe"/> mehr liefert.</summary>
    public const int Layout = 4;

    /// <summary>Art der Einträge mit der Kennung einer Datenverbindung; nie ein Suchtreffer.</summary>
    public const string ConnectionId = "connectionId";

    /// <summary>Arten für die Suche in einem bestimmten Feld (<see cref="LibrarySearch"/>). Die allgemeine Suche und die Treffer übergehen sie.</summary>
    public const string Printer = "printer", Font = "font", BarcodeContent = "barcodeContent", BarcodeType = "barcodeType", VariableType = "variableType",
        VariableDescription = "variableDescription", VariablePrompt = "variablePrompt", VariableDefault = "variableDefault";

    private const int MaxEntries = 5000;
    private const int MaxValue = 500;

    /// <summary>Größte Datei nach Einstellung und Grenze des Servers.</summary>
    public long MaxBytes(LibrarySettings library) => Math.Min(library.MaxFileMegabytes, options.MaxRequestMegabytes) * 1024L * 1024;

    /// <summary>Die Endung ist in den Einstellungen erlaubt.</summary>
    public async Task<LibrarySettings> RequireTypeAsync(string name, CancellationToken ct)
    {
        var library = await settings.GetAsync<LibrarySettings>(ct);
        var extension = Path.GetExtension(name).ToLowerInvariant();
        return library.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase) ? library : throw LibraryErrors.TypeNotAllowed.With(("name", name), ("extension", extension));
    }

    /// <summary>Prüft Art, Größe und Vorlage. Wirft, wenn etwas davon nicht angenommen wird. Vor der Transaktion aufrufen.</summary>
    /// <param name="name">Dateiname.</param>
    /// <param name="content">Inhalt.</param>
    /// <param name="folderId">Ordner, ab dem Verweise der Vorlage gelten.</param>
    /// <param name="ct">Abbruch.</param>
    /// <param name="way">Ordner darunter, die es noch nicht geben muss.</param>
    public async Task<IntakeContent> PrepareAsync(string name, byte[] content, string? folderId, CancellationToken ct, IReadOnlyList<string>? way = null)
    {
        var library = await RequireTypeAsync(name, ct);
        if (content.Length > MaxBytes(library)) throw LibraryErrors.FileTooLarge.With(("name", name), ("max", MaxBytes(library) / (1024 * 1024)));
        if (content.Length == 0) throw CommonErrors.Invalid.ForField("file", "library.fileEmpty", ("name", name));
        if (LibraryNames.KindOf(name) != LibraryFileKind.Template) return new IntakeContent { Prepared = contents.Prepare(content), Size = content.Length, Issues = "[]" };

        var report = await guard.InspectAsync(content, folderId, way ?? [], ct);
        if (report.Blocked) throw TemplateGuard.NotAccepted(report);
        var document = LabelFile.Deserialize(Encoding.UTF8.GetString(content));
        return new IntakeContent
        {
            Prepared = contents.Prepare(content), Size = content.Length, TemplateHash = TemplateHash.Of(document),
            Issues = SetzereiJson.Write(report.Issues.Where(i => !TemplateGuard.Environmental.Contains(i.Key))), Index = Describe(document) with { PrinterCommands = report.PrinterCommands },
            PrinterCommands = report.PrinterCommands,
        };
    }

    /// <summary>Schreibt Inhalt und Suchverzeichnis.</summary>
    public async Task PutAsync(DbTx tx, IntakeContent content)
    {
        await contents.PutAsync(tx, content.Prepared);
        if (content.Index is { } index) await WriteIndexAsync(tx, content.Sha256, index);
    }

    /// <summary>Baut Verzeichnisse neu, die eine ältere Fassung des Servers geschrieben hat.</summary>
    public async Task RefreshAsync(Db db, CancellationToken ct)
    {
        foreach (var sha in await db.ReadAsync(r => r.QueryAsync<string>("SELECT content_sha256 FROM library_contents WHERE layout < @Layout", new { Layout }), ct))
        {
            if (await contents.GetAsync(sha, ct) is not { } bytes) continue;
            var index = Describe(LabelFile.Deserialize(Encoding.UTF8.GetString(bytes))) with { PrinterCommands = (await guard.InspectAsync(bytes, null, ct)).PrinterCommands };
            await db.WriteAsync(async tx =>
            {
                await tx.ExecuteAsync("DELETE FROM library_index WHERE content_sha256 = @sha", new { sha });
                await tx.ExecuteAsync("DELETE FROM library_contents WHERE content_sha256 = @sha", new { sha });
                await WriteIndexAsync(tx, sha, index);
            }, ct);
        }
    }

    private static async Task WriteIndexAsync(DbTx tx, string sha, ContentIndex index)
    {
        var added = await tx.ExecuteAsync("INSERT INTO library_contents (content_sha256, layout, width, height, printer_commands) VALUES (@sha, @Layout, @Width, @Height, @PrinterCommands) ON CONFLICT (content_sha256) DO NOTHING",
            new { sha, Layout, index.Width, index.Height, index.PrinterCommands });
        if (added == 0) return;
        for (var i = 0; i < index.Entries.Count; i++)
        {
            var entry = index.Entries[i];
            await tx.ExecuteAsync("INSERT INTO library_index (content_sha256, number, kind, name, value, search) VALUES (@sha, @number, @Kind, @Name, @Value, @search)",
                new { sha, number = i, entry.Kind, entry.Name, entry.Value, search = SearchOf(entry) });
        }
    }

    /// <summary>Suchtext eines Eintrags. Eine Kennung soll niemand finden, der nach „01“ sucht.</summary>
    private static string SearchOf(ContentHit entry) => entry.Kind switch
    {
        ConnectionId or Printer or Font or BarcodeContent or BarcodeType or VariableType or VariableDescription or VariablePrompt or VariableDefault => "",
        "connection" or "global" => NameKey.Fold(entry.Value),
        _ => NameKey.Fold($"{entry.Name} {entry.Value}"),
    };

    /// <summary>Löscht Verzeichnisse von Inhalten, die keine Revision mehr hat.</summary>
    public static async Task ForgetUnusedAsync(DbTx tx)
    {
        const string unused = "NOT EXISTS (SELECT 1 FROM library_revisions r WHERE r.content_sha256 = c.content_sha256)";
        await tx.ExecuteAsync($"DELETE FROM library_index WHERE content_sha256 IN (SELECT c.content_sha256 FROM library_contents c WHERE {unused})");
        await tx.ExecuteAsync($"DELETE FROM library_contents WHERE content_sha256 IN (SELECT c.content_sha256 FROM library_contents c WHERE {unused})");
    }

    /// <summary>Globale Variablen, auf die eine Vorlage verweist. Ohne eigene Angabe gilt der Name in der Vorlage.</summary>
    internal static List<string> GlobalNames(LabelDocument document) =>
    [
        .. document.Labels.SelectMany(l => l.Variables).Concat(document.SolutionVariables).OfType<GlobalVariableReference>()
            .Select(v => string.IsNullOrWhiteSpace(v.GlobalName) ? v.Name : v.GlobalName.Trim()).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase),
    ];

    /// <summary>Schrift eines Textes: die des Druckers oder eine Schriftfamilie.</summary>
    internal static string? FontOf(TextItemBase text) => text.FontFamily is { Length: > 0 } family ? family : text.PrinterFont is { Length: > 0 } printer ? printer : null;

    /// <summary><c>prompt</c>, <c>counter</c>, <c>dateTime</c>, <c>constant</c>, <c>special</c> oder <c>global</c>.</summary>
    internal static string TypeOf(Variable variable) => variable switch
    {
        PromptVariable => "prompt", CounterVariable => "counter", DateTimeVariable => "dateTime", ConstantVariable => "constant", GlobalVariableReference => "global", _ => "special",
    };

    /// <summary>Vorgabe oder fester Wert einer Variable; bei Zählern der Startwert.</summary>
    internal static string? DefaultOf(Variable variable) => variable switch
    {
        PromptVariable prompt => prompt.DefaultValue, CounterVariable counter => counter.StartText ?? counter.Start.ToString(System.Globalization.CultureInfo.InvariantCulture), ConstantVariable constant => constant.Value,
        DateTimeVariable time => time.Format, _ => null,
    };

    /// <summary>Sammelt Namen, Texte, Barcodes, Bilder, Variablen und Maße einer Vorlage.</summary>
    internal static ContentIndex Describe(LabelDocument document)
    {
        var entries = new List<ContentHit>();
        foreach (var label in document.Labels)
        {
            Add("size", label.Name, FormattableString.Invariant($"{label.Setup.WidthMm:0.##} x {label.Setup.HeightMm:0.##} mm"));
            Add("text", label.Name, label.Description);
            Add(Printer, label.Name, label.Setup.Printer?.PrinterName);
            foreach (var item in ItemTree.All(label).Select(l => l.Item))
            {
                var name = item.Name is { Length: > 0 } own ? own : null;
                switch (item)
                {
                    case RichTextItem rich:
                        Add("text", name, string.Join(' ', rich.Paragraphs.Select(p => string.Concat(p.Runs.Select(r => r.Text)))));
                        foreach (var font in rich.Paragraphs.SelectMany(p => p.Runs).Select(r => r.FontFamily).Distinct()) Add(Font, name, font);
                        break;
                    case TextItemBase text:
                        Add("text", name, text.Content);
                        Add(Font, name, FontOf(text));
                        break;
                    case BarcodeItem barcode:
                        Add("barcode", name, $"{barcode.Symbology} {barcode.Content}");
                        Add(BarcodeType, name, barcode.Symbology.ToString());
                        Add(BarcodeContent, name, barcode.Content);
                        break;
                    case ImageItem image: Add("image", name, image.Path is { Length: > 0 and < 1000 } path ? path : image.OriginalFileName ?? name); break;
                    default: Add("object", null, name); break;
                }
            }
            foreach (var variable in label.Variables.OfType<Variable>())
            {
                Add("variable", variable.Name, string.Join(' ', new[] { variable.Name, variable.Description, variable is PromptVariable prompt ? prompt.Prompt : null }.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct()));
                Add(VariableType, variable.Name, TypeOf(variable));
                Add(VariableDescription, variable.Name, variable.Description);
                Add(VariablePrompt, variable.Name, (variable as PromptVariable)?.Prompt);
                Add(VariableDefault, variable.Name, DefaultOf(variable));
            }
        }
        foreach (var source in document.Labels.SelectMany(l => l.Databases).Where(d => d.SavedSource is not null).Select(d => (d.SavedSource!.Id, Name: string.IsNullOrEmpty(d.SavedSource.Name) ? d.Name : d.SavedSource.Name)).Distinct())
        {
            Add("connection", null, source.Name);
            Add(ConnectionId, null, source.Id);
        }
        foreach (var name in GlobalNames(document)) Add("global", null, name);
        var setup = document.PrimaryLabel.Setup;
        return new ContentIndex(Math.Round(setup.WidthMm, 2), Math.Round(setup.HeightMm, 2), entries);

        void Add(string kind, string? name, string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || entries.Count >= MaxEntries) return;
            // NUL nimmt PostgreSQL nicht an, Steuerzeichen helfen beim Suchen nicht.
            entries.Add(new ContentHit(kind, Plain(name), Plain(value)!));
        }

        static string? Plain(string? text) => string.IsNullOrWhiteSpace(text) ? null : new string([.. text.Take(MaxValue).Select(c => char.IsControl(c) || char.IsSurrogate(c) ? ' ' : c)]).Trim();
    }
}
