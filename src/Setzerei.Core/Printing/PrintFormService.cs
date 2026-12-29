// SPDX-License-Identifier: MIT
using System.Globalization;
using Plakette.Core.Data;
using Plakette.Core.Data.Databases;
using Plakette.Core.Model;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Printing;

/// <summary>Eingabefeld einer Vorlage.</summary>
internal sealed record PrintField
{
    public required string Name { get; init; }
    public required string Label { get; init; }
    public string? Description { get; init; }

    /// <summary><c>text</c>, <c>number</c>, <c>integer</c>, <c>currency</c>, <c>date</c>, <c>time</c> oder <c>counter</c>.</summary>
    public required string Type { get; init; }

    public bool Required { get; init; }
    public string Default { get; init; } = "";

    /// <summary>
    /// <see cref="Default"/> ist die nächste freie Nummer eines Zählers, der sich seinen Stand merkt. Wer sie nicht ändert, schickt sie nicht mit:
    /// Der Server vergibt beim Drucken selbst die nächste, auch wenn inzwischen jemand anderes gedruckt hat. Eine eingegebene gilt für einen Druck.
    /// </summary>
    public bool NextNumber { get; init; }

    public string? Sample { get; init; }
    public int? MinLength { get; init; }
    public int? MaxLength { get; init; }

    /// <summary>Der Wert muss genau <see cref="MaxLength"/> Zeichen haben.</summary>
    public bool FixedLength { get; init; }

    public bool Multiline { get; init; }

    /// <summary>Erlaubte Zeichen, z. B. <c>digits</c>; <c>any</c> = alle.</summary>
    public string Allowed { get; init; } = "any";

    public string? Minimum { get; init; }
    public string? Maximum { get; init; }
    public string? Prefix { get; init; }
    public string? Suffix { get; init; }

    /// <summary>Eingabeformat bei Datum und Uhrzeit; ohne eigenes der Vorlage das der Sprache des Servers.</summary>
    public string? Format { get; init; }

    public IReadOnlyList<string> Choices { get; init; } = [];
    public bool ChoicesOnly { get; init; }
}

/// <summary>Globale Variable mit ihrem heutigen Stand, nur zur Kenntnis.</summary>
internal sealed record PrintFormGlobal(string Name, string Value);

/// <summary>Vorlage in der Auswahl.</summary>
internal sealed record PrintTemplate(string Id, string Name, string Folder, bool Published)
{
    /// <summary>Fassung, die gedruckt wird.</summary>
    public required string Revision { get; init; }

    /// <summary>Der Handelnde darf das Vorschaubild der Ablage sehen; zum Drucken allein braucht es das Leserecht nicht.</summary>
    public required bool Preview { get; init; }

    /// <summary>Wann der Handelnde sie zuletzt gedruckt hat, nur unter den zuletzt benutzten.</summary>
    public DateTimeOffset? PrintedAt { get; init; }
}

/// <summary>Drucker in der Auswahl, auch Verbünde.</summary>
internal sealed record PrintTarget
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required PrinterConnection Connection { get; init; }
    public required string Language { get; init; }
    public required int Dpi { get; init; }

    /// <summary>Die Warteschlange ist angehalten, beim Verbund die aller Mitglieder.</summary>
    public required bool Held { get; init; }

    /// <summary>Aufträge gehen an einen anderen Drucker.</summary>
    public required bool Redirected { get; init; }

    /// <summary>Dieser Drucker, wenn der Handelnde ihn sehen darf.</summary>
    public NamedRef? RedirectTo { get; init; }

    /// <summary>Zustand; beim Verbund der des Mitglieds, das am ehesten drucken kann.</summary>
    public PrinterStatusInfo? Status { get; init; }

    /// <summary>Mitglieder eines Verbunds, auf denen der Handelnde drucken darf.</summary>
    public IReadOnlyList<string> Members { get; init; } = [];

    /// <summary>Aufträge, die davor warten.</summary>
    public required int Waiting { get; init; }

    /// <summary>Passt das gefragte Etikett auf das eingelegte Material? Null ohne Frage oder ohne Angabe am Drucker.</summary>
    public bool? Fits { get; init; }

    /// <summary>Eingelegtes Material; beim Verbund das des Mitglieds, auf das das Etikett nicht passt.</summary>
    public PrinterMedia? LoadedMedia { get; init; }

    /// <summary>Drucker, in dem <see cref="LoadedMedia"/> liegt, wenn es nicht dieser ist: Mitglied des Verbunds oder Ziel der Umleitung.</summary>
    public string? LoadedIn { get; init; }
}

/// <summary>Alles, was die Seite „Drucken“ zu einer Vorlage braucht.</summary>
internal sealed record PrintForm
{
    public required NamedRef Template { get; init; }
    public required string Path { get; init; }
    public required string Revision { get; init; }
    public required bool Published { get; init; }
    public required double WidthMm { get; init; }
    public required double HeightMm { get; init; }
    public required int Dpi { get; init; }

    /// <summary>Platz auf dem Material, zum Vergleich mit dem, was in den Druckern liegt.</summary>
    public required PrintPaper Paper { get; init; }

    public required IReadOnlyList<PrintField> Fields { get; init; }
    public IReadOnlyList<PrintFormGlobal> Globals { get; init; } = [];

    /// <summary>In der Vorlage hinterlegter Drucker, auf dem der Handelnde drucken darf.</summary>
    public string? PrinterId { get; init; }

    /// <summary>Eine Datenverbindung kann die Menge bestimmen.</summary>
    public bool UsesData { get; init; }

    /// <summary>Hinweise der Vorlagenprüfung.</summary>
    public IReadOnlyList<TemplateIssue> Issues { get; init; } = [];
}

/// <summary>Leitet Eingabefelder aus den Variablen einer Vorlage ab.</summary>
internal sealed class PrintFormService(
    Db db, PrintDataBuilder builder, PrinterChooser printers, ISettings settings, Clock clock, ILibrary? library = null, ITemplateGuard? guard = null, IGlobalVariables? globals = null, IPrinterDirectory? directory = null,
    IPrinterStatusSource? status = null)
{
    private const int MaxRecent = 6;
    private static readonly TimeSpan RecentSpan = TimeSpan.FromDays(90);

    /// <summary>Vorlagen, die der Handelnde drucken darf, nach Pfad oder Name.</summary>
    public async Task<Page<PrintTemplate>> TemplatesAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintSubmit);
        if (library is null) return new Page<PrintTemplate>([], null, 0);
        var page = await library.TemplatesAsync(access, query.Text, null, query.Limit, query.Cursor, ct, query.Sort);
        return page.Select(f => TemplateOf(access, f));
    }

    /// <summary>Die Vorlagen, die der Handelnde in den letzten Wochen gedruckt hat, die jüngste zuerst.</summary>
    public async Task<IReadOnlyList<PrintTemplate>> RecentAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintSubmit);
        if (library is null) return [];
        var used = await db.ReadAsync(r => r.QueryAsync<RecentRow>(
            "SELECT file_id, MAX(created_at) AS printed_at FROM print_jobs WHERE created_by_id = @me AND created_at >= @since AND file_id IS NOT NULL GROUP BY file_id ORDER BY printed_at DESC, file_id LIMIT 50",
            new { me = access.Actor.Id ?? "", since = clock.Now - RecentSpan }), ct);
        if (used.Count == 0) return [];
        var files = await library.GetAsync([.. used.Select(u => u.FileId)], ct);
        return [.. used.Select(u => (u.PrintedAt, File: files.GetValueOrDefault(u.FileId)))
            .Where(u => u.File is { Kind: LibraryFileKind.Template, Retired: false, PublishedRevision: not null } f && access.HasFolder(f.FolderId, FolderRight.See) && access.HasFolder(f.FolderId, FolderRight.Print))
            .Take(MaxRecent).Select(u => TemplateOf(access, u.File!) with { PrintedAt = u.PrintedAt })];
    }

    /// <summary>Die jüngsten eigenen Aufträge aus einer Herkunft, z. B. einer Web-Anwendung, mit dem gewählten Drucker oder Verbund.</summary>
    public async Task<IReadOnlyList<(PrintJobInfo Job, string RequestedPrinterId)>> OwnJobsAsync(IAccess access, string originKind, string originId, DateTimeOffset since, int limit, CancellationToken ct = default, string? jobId = null, string? key = null) =>
        access.Actor.Id is not { } me ? [] : [.. (await db.ReadAsync(r => r.QueryAsync<JobRow>(
            $"SELECT * FROM print_jobs WHERE created_by_id = @me AND created_at >= @since AND origin_kind = @originKind AND origin_id = @originId {(jobId is null ? "" : "AND id = @jobId")} {(key is null ? "" : "AND id IN (SELECT job_id FROM print_job_keys WHERE actor_key = @actor AND idem_key = @key)")} ORDER BY created_at DESC, id DESC LIMIT @limit",
            new { me, since, originKind, originId, limit, jobId, key, actor = PrintJobService.KeyActor(access.Actor) }), ct)).Select(j => (j.ToInfo(), j.RequestedPrinterId))];

    /// <summary>Vorlagen, die der Handelnde über eine Herkunft gedruckt hat, die zuletzt benutzte zuerst.</summary>
    public Task<IReadOnlyList<string>> OwnTemplatesAsync(IAccess access, string originKind, string originId, CancellationToken ct = default) => db.ReadAsync(r => r.QueryAsync<string>(
        "SELECT file_id FROM print_jobs WHERE created_by_id = @me AND created_at >= @since AND origin_kind = @originKind AND origin_id = @originId AND file_id IS NOT NULL GROUP BY file_id ORDER BY MAX(created_at) DESC, file_id LIMIT 50",
        new { me = access.Actor.Id ?? "", since = clock.Now - RecentSpan, originKind, originId }), ct);

    private static PrintTemplate TemplateOf(IAccess access, LibraryFileRef f) => new(f.Id, System.IO.Path.GetFileNameWithoutExtension(f.Name), f.Path.LastIndexOf('/') is > 0 and var end ? f.Path[..end].Trim('/') : "",
        f.PublishedRevision is not null) { Revision = f.PublishedRevision ?? f.Revision, Preview = access.HasFolder(f.FolderId, FolderRight.Read) };

    /// <summary>Drucker und Verbünde, auf denen der Handelnde drucken darf, nach Name. Mit <paramref name="paper"/> steht dabei, wo das Etikett passt.</summary>
    public async Task<IReadOnlyList<PrintTarget>> TargetsAsync(IAccess access, PrintPaper? paper = null, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintSubmit);
        if (directory is null) return [];
        var all = await directory.ListAsync(access, PrinterRight.Print, ct);
        var ids = all.SelectMany(p => p.MemberIds.Append(p.Id).Append(p.RedirectToId)).OfType<string>().Distinct().ToList();
        if (ids.Count == 0) return [];
        var states = status is null ? new Dictionary<string, PrinterStatusInfo>() : await status.GetAsync(ids, ct);
        var (known, waiting) = await db.ReadAsync(async r =>
        {
            var counts = await r.QueryAsync<WaitingRow>("SELECT printer_id, COUNT(*) AS jobs FROM print_jobs WHERE is_open = 1 AND printer_id {IN ids} GROUP BY printer_id", new { ids = JsonList.Of(ids) });
            return (await directory.GetAsync(r, ids), counts.ToDictionary(c => c.PrinterId, c => c.Jobs));
        }, ct);
        return [.. all.Select(p =>
        {
            var members = p.MemberIds.Select(id => known.GetValueOrDefault(id)).OfType<PrinterInfo>().Where(m => m.Enabled && access.HasPrinterGroup(m.GroupId, PrinterRight.Print)).ToList();
            var isGroup = p.Connection == PrinterConnection.Group;
            var redirect = PrintQueueService.RedirectOf(access, p, known);
            // Wohin es ginge: das Ziel der Umleitung nur, wenn der Handelnde es sehen darf
            List<PrinterInfo> devices = isGroup ? members : p.RedirectToId is null ? [p] : redirect is not null && known.TryGetValue(redirect.Id, out var target) ? [target] : [];
            var media = devices.ConvertAll(d => (Device: d, Loaded: PrinterMedia.Of(d.Definition.LoadedMedia)));
            var fits = media.ConvertAll(m => paper is null ? null : MediaFit.Check(paper, m.Loaded));
            var shown = fits.IndexOf(false) is >= 0 and var misfit ? media[misfit] : media.Count == 1 ? media[0] : default;
            return new PrintTarget
            {
                Id = p.Id,
                Name = p.Name,
                Connection = p.Connection,
                Language = EnumText.Of(p.Language),
                Dpi = isGroup && members.Count > 0 ? members[0].Dpi : p.Dpi,
                Held = isGroup ? members.Count > 0 && members.TrueForAll(m => m.Held) : p.Held,
                Redirected = p.RedirectToId is not null,
                RedirectTo = redirect,
                Status = isGroup ? members.Select(m => states.GetValueOrDefault(m.Id)).OfType<PrinterStatusInfo>().MinBy(s => Rank(s.Health)) : states.GetValueOrDefault(p.Id),
                Members = [.. members.Select(m => m.Name)],
                Waiting = isGroup ? members.Sum(m => waiting.GetValueOrDefault(m.Id)) : waiting.GetValueOrDefault(p.Id),
                Fits = fits.Contains(false) ? false : fits.Count > 0 && fits.TrueForAll(f => f == true) ? true : null,
                LoadedMedia = shown.Loaded,
                LoadedIn = shown.Loaded is not null && shown.Device.Id != p.Id ? shown.Device.Name : null,
            };
        })];
    }

    private static int Rank(PrinterHealth health) => health switch
    {
        PrinterHealth.Ready => 0,
        PrinterHealth.Warning => 1,
        PrinterHealth.Unknown => 2,
        PrinterHealth.Error => 3,
        _ => 4,
    };

    /// <summary>Eingabemaske zu einer Vorlage, die der Handelnde drucken darf.</summary>
    public async Task<PrintForm> GetAsync(IAccess access, string template, string? revision, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintSubmit);
        if (library is null || guard is null) throw CommonErrors.NotFound.Error();
        var file = await library.GetForPrintAsync(access, template, revision, TemplateUse.Print, ct);
        using var guarded = await guard.OpenAsync(access, file, TemplateUse.Print, ct);
        var document = guarded.Document;
        var setup = document.PrimaryLabel.Setup ?? new LabelSetup();
        var remembered = document.Variables.Any(v => v is { RememberLastValue: true }) ? await builder.RememberedValuesAsync(file.File.Id, ct) : null;
        var names = document.Variables.OfType<GlobalVariableReference>().Select(v => string.IsNullOrWhiteSpace(v.GlobalName) ? v.Name : v.GlobalName.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var current = names.Count == 0 || globals is null ? null : await globals.ReadAsync(names, ct);
        var general = await settings.GetAsync<GeneralSettings>(ct);
        var (culture, now) = (general.LabelCulture(), TimeZoneInfo.ConvertTime(clock.Now, general.Zone()));
        return new PrintForm
        {
            Template = new NamedRef(file.File.Id, System.IO.Path.GetFileNameWithoutExtension(file.File.Name)),
            Path = file.File.Path,
            Revision = file.Revision,
            Published = file.Published,
            WidthMm = setup.WidthMm,
            HeightMm = setup.HeightMm,
            Dpi = setup.Dpi,
            Paper = PrintPaper.Of(setup),
            Fields = [.. LabelDataEngine.PromptedVariables(document).Select(v => FieldOf(v, remembered, culture, now))],
            Globals = current is null ? [] : [.. names.Where(current.ContainsKey).Select(n => new PrintFormGlobal(n, current[n].Value))],
            PrinterId = await printers.StoredAsync(access, setup, ct),
            UsesData = DatabaseJob.HasDatabases(document),
            Issues = guarded.Issues,
        };
    }

    /// <summary>Namen, für die eine Vorlage Werte annimmt.</summary>
    public async Task<IReadOnlySet<string>> NamesAsync(IAccess access, string template, CancellationToken ct = default)
    {
        access.Require(Permissions.PrintSubmit);
        if (library is null || guard is null) throw CommonErrors.NotFound.Error();
        using var guarded = await guard.OpenAsync(access, await library.GetForPrintAsync(access, template, null, TemplateUse.Print, ct), TemplateUse.Print, ct);
        return guarded.Document.Variables.Where(v => v is PromptVariable or CounterVariable { PromptForStart: true }).Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Eingabefeld zu einer abgefragten Variablen.</summary>
    private static PrintField FieldOf(Variable variable, IReadOnlyDictionary<string, RememberedValue>? remembered, CultureInfo culture, DateTimeOffset now)
    {
        var common = new PrintField
        {
            Name = variable.Name,
            Label = variable.Name,
            Type = "text",
            Description = Text(variable.Description),
            Sample = Text(variable.SampleValue),
            MinLength = variable.MinLength,
            MaxLength = variable.MaxLength,
            FixedLength = variable.FixedLength,
            Allowed = EnumText.Of(variable.Allowed),
            Minimum = Text(variable.Minimum),
            Maximum = Text(variable.Maximum),
            Prefix = variable.Prefix,
            Suffix = variable.Suffix,
        };
        return variable switch
        {
            PromptVariable prompt => common with
            {
                Label = Text(prompt.Prompt) ?? prompt.Name,
                Type = EnumText.Of(prompt.DataType),
                Required = prompt.Required,
                Default = LabelDataEngine.InitialValue(prompt, remembered),
                Multiline = prompt.Multiline is { Lines: > 1 },
                Format = Text(prompt.InputFormat) ?? prompt.DataType switch
                {
                    InputDataType.Date => culture.DateTimeFormat.ShortDatePattern,
                    InputDataType.Time => culture.DateTimeFormat.ShortTimePattern,
                    _ => null,
                },
                Choices = prompt.Choices,
                ChoicesOnly = prompt.ChoicesOnly,
            },
            CounterVariable counter => common with
            {
                Type = counter.Mode == CounterMode.Numeric ? "counter" : "text",
                Default = LabelDataEngine.InitialValue(counter, remembered, now),
                NextNumber = counter.RememberLastValue,
            },
            _ => common,
        };
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class RecentRow
    {
        public string FileId { get; set; } = "";
        public DateTimeOffset PrintedAt { get; set; }
    }

    private sealed class WaitingRow
    {
        public string PrinterId { get; set; } = "";
        public int Jobs { get; set; }
    }
}
