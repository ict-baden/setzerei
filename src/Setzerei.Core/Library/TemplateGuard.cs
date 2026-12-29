// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Plakette.Core.Data;
using Plakette.Core.Data.Databases;
using Plakette.Core.Format;
using Plakette.Core.Model;
using Plakette.Core.Rendering;
using Plakette.Core.Rendering.Images;
using Setzerei.Core.Approval;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Library;

/// <summary>
/// Schließt alle Wege, auf denen eine Vorlage Dateien, Datenbanken, Netz oder Programme des Servers erreichen könnte:
/// <list type="bullet">
/// <item>Bilder und Hintergrund mit festem Pfad kommen als eingebettete Datei aus der Ablage.</item>
/// <item>Bilder und Textdateien, deren Pfad aus Werten entsteht, liest nur die <see cref="TemplateSandbox"/>.</item>
/// <item>Datenbanken gibt es nur als freigegebene Datenverbindung oder als Datei der Ablage.</item>
/// <item>Formulare, Aktionen, serielle Eingaben, Druck in Datei und Zeichenhilfen entfallen in der Arbeitskopie.</item>
/// </list>
/// Eigene Druckerbefehle erreichen nur den Drucker, können ihn aber verstellen. Sie sind ein Hinweis; neue nimmt der
/// <see cref="RevisionWriter"/> nur von Personen an, die Druckerbefehle senden dürfen.
/// Beim Anpassen an eine neue Fassung von Plakette hier prüfen, ob neue Objekte oder Datenquellen nach außen greifen.
/// </summary>
internal sealed partial class TemplateGuard(LibraryAssets assets, DataFolder folder, WorkAttempts attempts, IDataConnections? connections = null, IGlobalVariables? globals = null) : ITemplateGuard
{
    /// <summary>Befunde, die vom Umfeld abhängen und sich ohne Änderung der Vorlage erledigen können.</summary>
    public static readonly IReadOnlySet<string> Environmental = new HashSet<string>(StringComparer.Ordinal)
    {
        "library.issue.fileMissing", "library.issue.fileNotApproved", "library.issue.folderMissing", "library.issue.connectionMissing", "library.issue.connectionDisabled", "library.issue.globalMissing", "library.issue.fontMissing",
    };

    /// <summary>Befunde, mit denen eine Vorlage aus der Ablage hinausgreift; jeder andere Grund macht sie nur unbrauchbar.</summary>
    private static readonly IReadOnlySet<string> Outside = new HashSet<string>(StringComparer.Ordinal) { "library.issue.pathOutside", "library.issue.databaseTarget" };

    private const int MaxLabels = 100;
    private const int MaxItems = 10_000;
    private const int MaxSources = 5_000;
    private const int MaxDatabases = 50;
    private static readonly TimeSpan DatabaseTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan InspectTime = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _slots = new(Math.Clamp(Environment.ProcessorCount - 1, 2, 8));

    /// <inheritdoc/>
    public async Task<TemplateReport> InspectAsync(byte[] content, string? folderId, CancellationToken ct = default) => await InspectAsync(content, await assets.TreeAsync(ct), folderId, ct);

    /// <summary>Prüft für einen Ordner, den erst das Ablegen anlegt: Verweise wie <c>../Bilder/Logo.png</c> gelten ab diesem Ort.</summary>
    public async Task<TemplateReport> InspectAsync(byte[] content, string? folderId, IReadOnlyList<string> way, CancellationToken ct = default)
    {
        var (tree, place) = (await assets.TreeAsync(ct)).With(folderId, way);
        return await InspectAsync(content, tree, place, ct);
    }

    /// <summary>Prüft, als gäbe es die Ordner aus <paramref name="tree"/> schon; so lässt sich vor einer Übernahme sagen, was danach fehlt.</summary>
    /// <remarks>
    /// Die Prüfung rechnet ohne Unterbrechung. Deshalb laufen nur wenige zugleich, und wer zu lange wartet, bekommt einen Fehler; der Platz wird
    /// aber erst frei, wenn die Rechnung wirklich zu Ende ist.
    /// </remarks>
    public async Task<TemplateReport> InspectAsync(byte[] content, LibraryTree tree, string? folderId, CancellationToken ct = default)
    {
        var alone = attempts.IsAlone; // sonst könnte es auf einen Platz warten, dessen Inhaber auf das Alleinsein wartet
        if (!alone) await _slots.WaitAsync(ct);
        var running = Task.Run(async () =>
        {
            try
            {
                return await ReportAsync(content, tree, folderId, ct);
            }
            finally
            {
                if (!alone) _slots.Release();
            }
        }, CancellationToken.None);
        try
        {
            return await running.WaitAsync(InspectTime, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException && !running.IsCompleted)
        {
            _ = running.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            if (ex is TimeoutException) throw LibraryErrors.TimedOut.Error();
            throw;
        }
    }

    private Task<TemplateReport> ReportAsync(byte[] content, LibraryTree tree, string? folderId, CancellationToken ct) =>
        // Hier liest der Server einen fremden Inhalt zum ersten Mal: Reißt er ihn mit, wird er nach dem zweiten Ausfall abgelehnt.
        attempts.RunSharedAsync($"library.inspect:{Convert.ToHexStringLower(SHA256.HashData(content))}", async () =>
        {
            using var sandbox = new TemplateSandbox(assets, tree, null, TemplateUse.Preview, drafts: true, folder.Temp, ct);
            var work = await PrepareAsync(content, tree, folderId, null, TemplateUse.Preview, drafts: true, sandbox, open: false, ct);
            return new TemplateReport(work.Issues, work.Dependencies) { PrinterCommands = work.PrinterCommands };
        }, ct);

    /// <inheritdoc/>
    public async Task<TemplateLinks> LinksAsync(byte[] content, string? folderId, CancellationToken ct = default)
    {
        var tree = await assets.TreeAsync(ct);
        using var sandbox = new TemplateSandbox(assets, tree, null, TemplateUse.Print, drafts: false, folder.Temp, ct);
        var links = new List<TemplateFileLink>();
        var work = await PrepareAsync(content, tree, folderId, null, TemplateUse.Print, drafts: false, sandbox, open: false, ct, links: links);
        return work.Document is null ? TemplateLinks.None : new TemplateLinks(links, work.ValuePaths, [.. work.Dependencies.Where(d => d.Kind == "connection").Select(d => d.Name)]);
    }

    /// <inheritdoc/>
    public async Task<GuardedTemplate> OpenAsync(IAccess access, TemplateFile template, TemplateUse use, CancellationToken ct = default)
    {
        var limits = new TemplateLimits();
        var tree = await assets.TreeAsync(ct);
        var drafts = use == TemplateUse.Preview || !template.Published;
        var sandbox = new TemplateSandbox(assets, tree, access, use, drafts, folder.Temp, ct);
        IDataConnectionScope? scope = null;
        try
        {
            var approved = template.Published ? await assets.ApprovedAsync(template.RevisionId, ct) : null;
            var work = await PrepareAsync(template.Content, tree, template.File.FolderId, access, use, drafts, sandbox, open: true, ct, approved);
            var refused = work.Issues.Where(i => i.Severity == TemplateIssueSeverity.Blocked || (i.Severity == TemplateIssueSeverity.Error && use == TemplateUse.Print)).ToList();
            if (refused.Count > 0 || work.Document is null) throw Refusal(refused);
            if (work.ConnectionIds.Count > 0)
            {
                scope = await connections!.OpenAsync(work.ConnectionIds, limits.MaxRecords, ct);
                CheckConnections(scope, work, use);
            }
            DatabaseContext? databases = null;
            if (work.UsesDatabases)
            {
                databases = (scope?.Context ?? new DatabaseContext
                {
                    Logins = new NoLogins(), DataSources = new SavedDataSources(null, []), ConnectTimeout = DatabaseTimeout, CommandTimeout = DatabaseTimeout,
                    MaxFileBytes = 64L * 1024 * 1024, MaxUnpackedBytes = 256L * 1024 * 1024, MaxRecords = limits.MaxRecords,
                }).WithConfirmed(work.ConfirmedQueries);
            }
            return new GuardedTemplate
            {
                Source = template, Document = work.Document, ReadFile = sandbox.ReadFile, Connections = scope, Databases = databases, CleanUp = sandbox, Limits = limits,
                Issues = work.Issues, HelperNames = work.HelperNames, ReadsOutside = work.Dependencies.Count > 0 || work.ReadsAtRuntime,
            };
        }
        catch
        {
            scope?.Dispose();
            sandbox.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Bestätigt eigene Abfragen, soweit die Verbindung sie erlaubt. Geprüft werden nur Datenbanken mit Datenverbindung; Dateien der Ablage gehören
    /// nicht zu dieser Umgebung und sind schon behandelt. Für eine Vorschau reicht der Befund, damit sich die Vorlage trotzdem ansehen lässt.
    /// </summary>
    private static void CheckConnections(IDataConnectionScope scope, Work work, TemplateUse use)
    {
        foreach (var database in work.Document!.Labels.SelectMany(l => l.Databases).Where(d => d.SavedSource?.Id is { } id && work.ConnectionIds.Contains(id)))
        {
            try
            {
                scope.Check(new LabelDocument { Labels = [new LabelDefinition { Databases = [database] }] });
            }
            catch (ApiException ex) when (use == TemplateUse.Preview && ex.Status < 500)
            {
                work.Add(TemplateIssueSeverity.Error, ex.Key, null, [.. ex.Args?.Select(a => (a.Key, a.Value)) ?? []]);
            }
        }
    }

    /// <summary>Warum eine Vorlage nicht in die Ablage darf: Zugriff nach außen (SET-2012) oder unlesbar und über den Grenzen (SET-2013).</summary>
    public static ApiException NotAccepted(TemplateReport report)
    {
        var blocked = report.Issues.Where(i => i.Severity == TemplateIssueSeverity.Blocked).ToList();
        return Refusal(blocked, blocked.Exists(i => Outside.Contains(i.Key)) ? LibraryErrors.TemplateBlocked : LibraryErrors.TemplateInvalid);
    }

    /// <summary>Fehler mit den Befunden am Feld <c>template</c>.</summary>
    public static ApiException Refusal(IReadOnlyList<TemplateIssue> issues, ErrorCode? code = null) =>
        new((code ?? LibraryErrors.TemplateInvalid).Status, (code ?? LibraryErrors.TemplateInvalid).Code, (code ?? LibraryErrors.TemplateInvalid).Key)
        {
            Fields = new Dictionary<string, IReadOnlyList<FieldError>> { ["template"] = [.. issues.Take(50).Select(i => new FieldError(i.Key, i.Args))] },
        };

    /// <summary>
    /// Der Grund, warum sich eine Vorlage nicht lesen lässt, in jeder Sprache: Plakette liefert ihn als fertigen Satz, gelesen wird er womöglich
    /// erst später und in einer anderen Sprache als der, in der die Anfrage kam (abgelehntes Speichern am Netzlaufwerk).
    /// </summary>
    private static Dictionary<string, Dictionary<string, string>> Unreadable(byte[] content, CancellationToken ct)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var text = Encoding.UTF8.GetString(content);
        var before = CultureInfo.CurrentUICulture;
        try
        {
            foreach (var language in ProductInfo.Languages)
            {
                ct.ThrowIfCancellationRequested();
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
                try
                {
                    LabelFile.Deserialize(text);
                }
                catch (LabelFileException ex)
                {
                    result[language] = new Dictionary<string, string> { ["detail"] = ex.Message };
                }
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
        return result;
    }

    private async Task<Work> PrepareAsync(byte[] content, LibraryTree tree, string? folderId, IAccess? access, TemplateUse use, bool drafts, TemplateSandbox sandbox, bool open, CancellationToken ct,
        IReadOnlyDictionary<string, ApprovedFile>? approved = null, List<TemplateFileLink>? links = null)
    {
        var work = new Work(tree, folderId, access, use, drafts, sandbox, open, ct) { Approved = approved, Links = links };
        LabelDocument document;
        try
        {
            document = LabelFile.Deserialize(new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(content));
        }
        catch (Exception ex) when (ex is LabelFileException or DecoderFallbackException or ArgumentException)
        {
            if (ex is LabelFileException) work.Add(TemplateIssueSeverity.Blocked, "library.issue.unreadable", null, ("detail", ex.Message), (LocalizedText.ByLanguage, Unreadable(content, ct)));
            else work.Add(TemplateIssueSeverity.Blocked, "library.issue.unreadable", null, ("detail", ""));
            return work;
        }
        if (!CheckSize(work, document)) return work;
        PrinterCommands(work, document);
        // Plakette druckt auf Wunsch alle Etiketten einer Datei; der Server druckt das erste. Wer mehrere hat, soll es vorher lesen.
        if (document.Labels.Count > 1) work.Add(TemplateIssueSeverity.Warning, "library.issue.firstLabelOnly", null, ("count", document.Labels.Count), ("label", document.PrimaryLabel.Name));
        const int longest = TemplateLimits.MaxCounterLength;
        foreach (var counter in document.Variables.OfType<CounterVariable>().Where(c => c.Mode != CounterMode.Numeric))
        {
            if (new[] { counter.StartText, counter.Minimum, counter.Maximum }.Any(t => t?.Length > longest) || (counter.FixedLength && counter.MaxLength > longest))
                work.Add(TemplateIssueSeverity.Error, "library.issue.counterTooLong", null, ("name", counter.Name), ("max", longest));
        }
        // Formulare führen Aktionen aus: Programme, Dateien, HTTP, SQL, Schnittstellen. Gedruckt werden sie nie.
        document.Forms = [];
        document.StartFormId = null;
        RemoveActions(document.SolutionVariables);
        foreach (var label in document.Labels)
        {
            label.PrintFormId = null;
            label.StoreFormId = null;
            RemoveActions(label.Variables);
            label.Setup.Print.OutputFile = null;
            label.Setup.Print.AppendToFile = false;
        }
        // Danach prüfen: Fehler in Formularen, die hier nie laufen, sollen den Druck nicht verhindern.
        // Was einer gespeicherten Datenquelle an Angaben zum Ziel fehlt, liefert die Datenverbindung des Servers.
        var saved = document.Labels.SelectMany(l => l.Databases ?? []).Where(d => d?.SavedSource is not null).Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var issue in LabelValidator.Validate(document))
        {
            if (issue is { Code: "data.required", DataSource: { } source } && saved.Contains(source)) continue;
            work.Add(issue.Severity == IssueSeverity.Error ? TemplateIssueSeverity.Error : TemplateIssueSeverity.Warning, "library.issue.structure", issue.ItemId, ("code", issue.Code), ("detail", issue.Message));
        }
        foreach (var label in document.Labels)
        {
            var sources = new HelperSources(document, label);
            await ImagesAsync(work, document, label, sources);
            FileLinks(work, label, sources);
            await DatabasesAsync(work, label);
            work.HelperNames.UnionWith(sources.Added);
        }
        await ConnectionsAsync(work, document);
        await GlobalsAsync(work, document);
        Fonts(work, document);
        work.Document = document;
        return work;
    }

    private static bool CheckSize(Work work, LabelDocument document)
    {
        var limits = new TemplateLimits();
        document.Labels ??= [];
        document.Labels.RemoveAll(l => l is null);
        if (document.Labels.Count is 0 or > MaxLabels) return Refuse("library.issue.tooManyLabels", ("max", MaxLabels));
        if (ItemTree.All(document).Take(MaxItems + 1).Count() > MaxItems) return Refuse("library.issue.tooManyItems", ("max", MaxItems));
        foreach (var label in document.Labels)
        {
            if ((label.Variables?.Count ?? 0) + (label.Functions?.Count ?? 0) > MaxSources) return Refuse("library.issue.tooManySources", ("max", MaxSources));
            if ((label.Databases?.Count ?? 0) > MaxDatabases) return Refuse("library.issue.tooManyDatabases", ("max", MaxDatabases));
            var setup = label.Setup;
            var height = Math.Max(setup.HeightMm, setup.VariableLength is { } variable ? variable.MaxHeightMm ?? LabelSetup.MaxHeightMm : 0);
            var pixels = Units.ToDots(setup.WidthMm, setup.Dpi) * Units.ToDots(height, setup.Dpi) * (double)Math.Max(1, setup.Layout.Columns) * Math.Max(1, setup.Layout.Rows);
            if (pixels > limits.MaxPixels) return Refuse("library.issue.tooLarge", ("label", label.Name));
        }
        return true;

        bool Refuse(string key, (string, object?) arg)
        {
            work.Add(TemplateIssueSeverity.Blocked, key, null, arg);
            return false;
        }
    }

    /// <summary>
    /// Eingeschaltete eigene Befehle vor und nach dem Etikett, an Variablen und Objekten. Der Fingerabdruck hängt nur an den Befehlen, nicht am
    /// Platz: Wer ein Feld verschiebt oder umbenennt, ändert keinen Befehl.
    /// </summary>
    private static void PrinterCommands(Work work, LabelDocument document)
    {
        var codes = document.Labels.SelectMany(l => new[] { l.Setup?.ZplBefore, l.Setup?.ZplAfter }.Concat((l.Variables ?? []).Where(v => v is not null).SelectMany(v => new[] { v.ZplBefore, v.ZplAfter })))
            .Concat((document.SolutionVariables ?? []).Where(v => v is not null).SelectMany(v => new[] { v.ZplBefore, v.ZplAfter }))
            .Concat(ItemTree.All(document).Select(l => l.Item.FieldZpl))
            .Where(c => c is { Enabled: true } && !string.IsNullOrWhiteSpace(c.Code)).Select(c => c!.Code.ReplaceLineEndings("\n").Trim()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (codes.Count == 0) return;
        work.PrinterCommands = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001F', codes))));
        var names = codes.SelectMany(c => CommandName().Matches(c).Select(m => m.Value.ToUpperInvariant())).Distinct(StringComparer.Ordinal).ToList();
        work.Add(TemplateIssueSeverity.Warning, "library.issue.printerCommands", null, ("commands", names.Count == 0 ? Short(codes[0]) : string.Join(' ', names.Take(20)) + (names.Count > 20 ? " …" : "")));
    }

    /// <summary>Name eines ZPL-Befehls: Zeichen für Befehl oder Steuerung und zwei Zeichen, bei Schriften nur eines.</summary>
    [GeneratedRegex("[\\^~][A-Za-z][A-Za-z0-9@]?")]
    private static partial Regex CommandName();

    private static void RemoveActions(IEnumerable<Variable?>? variables)
    {
        foreach (var variable in variables ?? [])
        {
            if (variable is null) continue;
            variable.OnChange = [];
            if (variable is PromptVariable prompt) prompt.SerialInput = null;
        }
    }

    // ---- Bilder ----

    private async Task ImagesAsync(Work work, LabelDocument document, LabelDefinition label, HelperSources sources)
    {
        foreach (var item in ItemTree.All(label).Select(l => l.Item))
        {
            if (item is TracingImageItem tracing) tracing.Path = null; // Zeichenhilfe des Designers, wird nie gedruckt
            if (item is not ImageItem image || image.Path is not { } path) continue;
            image.Path = null;
            if (!string.IsNullOrWhiteSpace(image.ImageBase64) || image.AssetId is not null || path.Trim().Length == 0) continue; // eingebettete Daten gehen vor
            var template = Template.Parse(path);
            if (!template.IsValid) work.Add(TemplateIssueSeverity.Error, "library.issue.pathInvalid", image.Id, ("path", path));
            else if (!template.HasPlaceholders) await FixedImageAsync(work, template.Render(new Dictionary<string, string>()), image.Id, (bytes, name) => LabelImages.Embed(document, image, bytes, name));
            else if (Runtime(work, sources, path, template, TemplateSandbox.Images, image.Id) is { } rewritten) image.Path = rewritten;
        }
        if (label.Setup.Background is { ImagePath: { } backgroundPath } background)
        {
            background.ImagePath = null;
            if (string.IsNullOrWhiteSpace(background.ImageBase64) && background.AssetId is null && backgroundPath.Trim().Length > 0)
                await FixedImageAsync(work, backgroundPath, null, (bytes, name) => LabelImages.Embed(document, background, bytes, name));
        }
    }

    private async Task FixedImageAsync(Work work, string path, string? itemId, Action<byte[], string?> embed)
    {
        var (bytes, name) = (InlineImage(path), (string?)null);
        if (bytes is null)
        {
            if (await FileAsync(work, path, itemId) is not { } asset) return;
            if (!work.Open) return;
            (bytes, name) = (await work.Sandbox.LoadAsync(asset), asset.Name);
        }
        try
        {
            embed(bytes, name);
        }
        catch (Exception ex) when (ex is ImageDecodeException or ArgumentException or NotSupportedException or InsufficientMemoryException)
        {
            work.Add(TemplateIssueSeverity.Error, "library.issue.imageBroken", itemId, ("path", Short(path)));
        }
    }

    /// <summary>Bilddaten, die statt eines Pfades im Feld stehen.</summary>
    private static byte[]? InlineImage(string value)
    {
        var text = value.Trim();
        if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = text.IndexOf(',');
            if (comma < 0) return null;
            text = text[(comma + 1)..].Trim();
        }
        else if (text.Length < 16 || text.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('+' or '/' or '='))) return null;
        try
        {
            var bytes = Convert.FromBase64String(text);
            return ImageFormats.Detect(bytes) == ImageFormat.Unknown ? null : bytes;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    // ---- Dateien, deren Name aus Werten entsteht ----

    private static void FileLinks(Work work, LabelDefinition label, HelperSources sources)
    {
        for (var i = 0; i < label.Functions.Count; i++)
        {
            if (label.Functions[i] is not FileLinkFunction link || sources.Owns(link)) continue;
            if (link.Content == FileLinkContent.Graphic)
            {
                // Liefert nur den Pfad für ein Bildobjekt; gelesen wird er dort.
                label.Functions[i] = new ConcatenateFunction { Name = link.Name, Description = link.Description, IsPrivate = link.IsPrivate, Parts = [link.FileName] };
                continue;
            }
            var template = Template.Parse(link.FileName);
            if (!template.IsValid)
            {
                work.Add(TemplateIssueSeverity.Error, "library.issue.pathInvalid", null, ("path", link.FileName));
                link.FileName = $"{work.Sandbox.Root}/{TemplateSandbox.Refused}";
                continue;
            }
            link.FileName = Runtime(work, sources, link.FileName, template, TemplateSandbox.Texts, null) ?? $"{work.Sandbox.Root}/{TemplateSandbox.Refused}";
        }
    }

    /// <summary>
    /// Pfad aus Werten: Der feste Anfang bis zum letzten Trenner wird jetzt aufgelöst, der Rest beim Rechnen. Werte mit <c>..</c> gelten nicht.
    /// Liefert den Ausdruck, der den ursprünglichen ersetzt, oder <c>null</c>, wenn er abgelehnt ist.
    /// </summary>
    private static string? Runtime(Work work, HelperSources sources, string source, Template template, string branch, string? itemId)
    {
        var fixedStart = template.Parts is [{ IsPlaceholder: false } first, ..] ? first.Text : "";
        var cut = fixedStart.LastIndexOfAny(['/', '\\']) + 1;
        var directory = fixedStart[..cut];
        string? folderId = work.FolderId;
        var image = branch == TemplateSandbox.Images;
        var inline = image && fixedStart.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase);
        var missing = false;
        if (!inline && (directory.Length > 0 || fixedStart.Contains(':')))
        {
            if (LibraryAssets.Normalize(work.Tree, work.FolderId, directory.Length == 0 ? fixedStart : directory) is not { } parts || fixedStart.Contains(':'))
            {
                work.Add(TemplateIssueSeverity.Blocked, "library.issue.pathOutside", itemId, ("path", Short(source)));
                return null;
            }
            missing = !work.Tree.TryResolve(parts, out folderId);
            if (missing) work.Add(TemplateIssueSeverity.Error, "library.issue.folderMissing", itemId, ("path", Short(source)));
        }
        work.ReadsAtRuntime = true;
        if (!missing) work.ValuePaths.Add(new TemplateValuePath(Short(source), folderId));
        var rest = Template.Escape(inline ? fixedStart : fixedStart[cut..]) + string.Concat(template.Parts.Skip(fixedStart.Length > 0 ? 1 : 0).Select(p => p.IsPlaceholder ? Template.Placeholder(p.Text) : Template.Escape(p.Text)));
        var place = missing ? "fehlt" : folderId ?? TemplateSandbox.RootFolder;
        // Ein Wert kann auch selbst das Bild sein (Base64 oder „data:“), aber nur, wenn ihm kein fester Text vorausgeht.
        return sources.Rewrite(work.Sandbox.Root, branch, place, rest, mayBeInline: image && (inline || fixedStart.Length == 0));
    }

    // ---- Datenbanken ----

    private async Task DatabasesAsync(Work work, LabelDefinition label)
    {
        label.Databases.RemoveAll(d => d is null);
        foreach (var database in label.Databases)
        {
            work.UsesDatabases = true;
            var old = database.Connection ?? new DatabaseConnection();
            database.Connection = new DatabaseConnection { TimeoutSeconds = old.TimeoutSeconds is { } seconds ? Math.Clamp(seconds, 1, (int)DatabaseTimeout.TotalSeconds) : null };
            // Eine gespeicherte Datenquelle gilt nur über die freigegebene Datenverbindung; die Kopie ihrer Zugangsdaten in der Vorlage ist oben gelöscht.
            if (database.SavedSource is not null) continue;
            if (database.Kind is not (DatabaseKind.Csv or DatabaseKind.Excel or DatabaseKind.Sqlite or DatabaseKind.Dbase))
            {
                work.Add(TemplateIssueSeverity.Blocked, "library.issue.databaseTarget", null, ("name", database.Name));
                continue;
            }
            if (string.IsNullOrWhiteSpace(old.FilePath))
            {
                work.Add(TemplateIssueSeverity.Error, "library.issue.databaseWithoutFile", null, ("name", database.Name));
                continue;
            }
            if (await FileAsync(work, old.FilePath, null) is not { } asset || !work.Open) continue;
            database.Connection.FilePath = await work.Sandbox.MaterializeAsync(asset);
            // Eigenes SQL trifft nur die zwischengelegte Kopie, läuft lesend und endet mit dem Budget aus LabelDatabases.
            if (database.Kind == DatabaseKind.Sqlite && DatabaseConnector.QueryKey(database) is { } key) work.ConfirmedQueries.Add(key);
        }
    }

    private async Task ConnectionsAsync(Work work, LabelDocument document)
    {
        var saved = document.Labels.SelectMany(l => l.Databases).Where(d => d.SavedSource is not null).ToList();
        if (saved.Count == 0) return;
        var wanted = saved.SelectMany(d => new[] { d.SavedSource!.Id, d.SavedSource.Name }).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal).ToList();
        var found = connections is null ? new Dictionary<string, DataConnectionInfo>() : await connections.FindAsync(wanted, work.Ct);
        foreach (var database in saved)
        {
            var reference = database.SavedSource!;
            var name = string.IsNullOrEmpty(reference.Name) ? database.Name : reference.Name;
            var info = (reference.Id is { Length: > 0 } id ? found.GetValueOrDefault(id) : null) ?? (reference.Name is { Length: > 0 } text ? found.GetValueOrDefault(text) : null);
            work.Depend("connection", name, info?.Id);
            if (info is null) work.Add(TemplateIssueSeverity.Error, "library.issue.connectionMissing", null, ("name", name));
            else if (!info.Enabled) work.Add(TemplateIssueSeverity.Error, "library.issue.connectionDisabled", null, ("name", info.Name));
            else
            {
                (reference.Id, reference.Name) = (info.Id, info.Name);
                work.ConnectionIds.Add(info.Id);
            }
        }
    }

    private async Task GlobalsAsync(Work work, LabelDocument document)
    {
        var names = ContentIntake.GlobalNames(document);
        if (names.Count == 0) return;
        var known = globals is null ? null : new HashSet<string>((await globals.ReadAsync(names, work.Ct)).Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var exists = known?.Contains(name) == true;
            work.Depend("global", name, exists ? name : null);
            if (!exists) work.Add(TemplateIssueSeverity.Error, "library.issue.globalMissing", null, ("name", name));
        }
    }

    // ---- Schriften ----

    private static void Fonts(Work work, LabelDocument document)
    {
        var known = new HashSet<string>(FontCatalog.SystemFamilies.Concat(FontMap.Current.Substitutions.Keys).Concat(FontMap.Current.Mappings.Select(m => m.Family)), StringComparer.OrdinalIgnoreCase);
        var used = ItemTree.All(document).Select(l => l.Item).SelectMany(i => i switch
        {
            TextItemBase { Font: not TextFont.Printer } text => [text.FontFamily],
            RichTextItem rich => rich.Paragraphs.SelectMany(p => p.Runs).Select(r => r.FontFamily),
            BarcodeItem { HumanReadableFont: { } font } => [font.Family],
            _ => Enumerable.Empty<string?>(),
        });
        foreach (var family in used.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).Where(f => !known.Contains(f!)))
            work.Add(TemplateIssueSeverity.Warning, "library.issue.fontMissing", null, ("name", family));
    }

    private async Task<AssetRef?> FileAsync(Work work, string path, string? itemId)
    {
        if (LibraryAssets.Normalize(work.Tree, work.FolderId, path) is not { } parts)
        {
            work.Add(TemplateIssueSeverity.Blocked, "library.issue.pathOutside", itemId, ("path", Short(path)));
            return null;
        }
        if (work.Links is { } links)
        {
            links.Add(await assets.LinkAsync(work.Tree, parts, path, work.Ct));
            return null;
        }
        var asset = await assets.FindAsync(work.Tree, parts, work.Access, work.Use, work.Drafts, work.Ct);
        if (asset is not null && work.Approved?.GetValueOrDefault(path) is { } approved)
        {
            if (approved.ContentSha256 is { } content) asset = asset with { Name = approved.Name ?? asset.Name, ContentSha256 = content, Size = approved.Size };
            else if (!await assets.IsGovernedAsync(asset.FolderId, work.Ct))
            {
                // Bei der Freigabe gab es die Datei nicht; dazugelegt hat sie danach jemand allein.
                work.Depend("file", Short(path), asset.FileId);
                work.Add(TemplateIssueSeverity.Error, "library.issue.fileNotApproved", itemId, ("path", Short(path)));
                return null;
            }
        }
        work.Depend("file", Short(path), asset?.FileId);
        if (asset is null) work.Add(TemplateIssueSeverity.Error, "library.issue.fileMissing", itemId, ("path", Short(path)));
        return asset;
    }

    private static string Short(string text) => text.Length <= 200 ? text : text[..200] + "…";

    /// <summary>Zustand einer Prüfung.</summary>
    private sealed class Work(LibraryTree tree, string? folderId, IAccess? access, TemplateUse use, bool drafts, TemplateSandbox sandbox, bool open, CancellationToken ct)
    {
        private const int MaxIssues = 200;
        private readonly List<TemplateIssue> _issues = [];
        private readonly List<TemplateDependency> _dependencies = [];

        public LibraryTree Tree => tree;
        public string? FolderId => folderId;
        public IAccess? Access => access;
        public TemplateUse Use => use;
        public bool Drafts => drafts;
        public TemplateSandbox Sandbox => sandbox;
        public bool Open => open;
        public CancellationToken Ct => ct;

        /// <summary>Mit der Freigabe festgehaltene Dateien nach ihrem Pfad.</summary>
        public IReadOnlyDictionary<string, ApprovedFile>? Approved { get; init; }

        /// <summary>Nur sammeln, was gebraucht würde, statt es zu laden.</summary>
        public List<TemplateFileLink>? Links { get; init; }

        public List<TemplateValuePath> ValuePaths { get; } = [];
        public LabelDocument? Document { get; set; }
        public string? PrinterCommands { get; set; }
        public bool UsesDatabases { get; set; }
        public bool ReadsAtRuntime { get; set; }
        public HashSet<string> ConnectionIds { get; } = new(StringComparer.Ordinal);
        public List<string> ConfirmedQueries { get; } = [];
        public HashSet<string> HelperNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<TemplateIssue> Issues => [.. _issues.OrderByDescending(i => i.Severity)];
        public IReadOnlyList<TemplateDependency> Dependencies => _dependencies;

        public void Add(TemplateIssueSeverity severity, string key, string? itemId, params (string Name, object? Value)[] args)
        {
            // Unzulässiges immer melden, sonst reicht eine begrenzte Zahl.
            if (_issues.Count < MaxIssues || severity == TemplateIssueSeverity.Blocked) _issues.Add(new TemplateIssue(severity, key, args.ToDictionary(a => a.Name, a => a.Value), itemId));
        }

        public void Depend(string kind, string name, string? targetId)
        {
            var dependency = new TemplateDependency(kind, name, targetId);
            if (!_dependencies.Contains(dependency)) _dependencies.Add(dependency);
        }
    }

    /// <summary>Hilfsquellen in der Arbeitskopie, die Pfade aus Werten durch die <see cref="TemplateSandbox"/> führen.</summary>
    private sealed class HelperSources(LabelDocument document, LabelDefinition label)
    {
        private readonly HashSet<string> _names = new(
            label.Variables.Concat(document.SolutionVariables).Select(v => v?.Name).Concat(label.Functions.Select(f => f?.Name)).Concat(label.Databases.Select(d => d?.Name)).OfType<string>(), StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _known = new(StringComparer.Ordinal);
        private readonly HashSet<DataFunction> _own = [];
        private int _number;

        /// <summary>Namen der angelegten Quellen.</summary>
        public List<string> Added { get; } = [];

        public bool Owns(DataFunction function) => _own.Contains(function);

        /// <summary>Legt die Hilfsquellen an und liefert den Ausdruck für den Pfad des Bildes bzw. der Textdatei.</summary>
        public string Rewrite(string root, string branch, string place, string rest, bool mayBeInline)
        {
            var key = $"{branch}\n{place}\n{mayBeInline}\n{rest}";
            if (_known.TryGetValue(key, out var known)) return known;
            var value = Name();
            label.Variables.Add(new ConstantVariable { Name = value, Value = rest });
            var path = $"IF(ISERROR(FIND(\"..\"; [{value}])); \"{branch}/{place}/\" & [{value}]; \"{TemplateSandbox.Refused}\")";
            const string isData = "OR(LOWER(LEFT([{0}]; 5)) = \"data:\"; AND(LEN([{0}]) >= 64; ISERROR(FIND(\".\"; [{0}]))))";
            var inline = isData.Replace("{0}", value, StringComparison.Ordinal);
            var file = Function(mayBeInline ? $"IF({inline}; \"{TemplateSandbox.Empty}\"; {path})" : path);
            var target = $"{Template.Escape(root)}/{Template.Placeholder(file)}";
            string result;
            if (branch == TemplateSandbox.Texts) result = target;
            else
            {
                var bytes = new FileLinkFunction { Name = Name(), FileName = target, Encoding = FileEncoding.Ascii, Content = FileLinkContent.Text };
                label.Functions.Add(bytes);
                _own.Add(bytes);
                result = "data:image/png;base64," + Template.Placeholder(bytes.Name);
                if (mayBeInline) result += Template.Placeholder(Function($"IF({inline}; IF(LOWER(LEFT([{value}]; 5)) = \"data:\"; MID([{value}]; FIND(\",\"; [{value}]) + 1; 1000000); [{value}]); \"\")"));
            }
            return _known[key] = result;
        }

        private string Function(string expression)
        {
            var function = new FormulaFunction { Name = Name(), Expression = expression };
            label.Functions.Add(function);
            _own.Add(function);
            return function.Name;
        }

        private string Name()
        {
            string name;
            do name = $"ablage_{++_number}";
            while (!_names.Add(name));
            Added.Add(name);
            return name;
        }
    }

    private sealed class NoLogins : IDatabaseLogins
    {
        public DatabaseLogin? Get(DatabaseSource database) => null;
    }
}
