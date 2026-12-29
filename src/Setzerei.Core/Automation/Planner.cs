// SPDX-License-Identifier: MIT
using System.Globalization;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Core.Automation;

/// <summary>Was über eine Eingabe bekannt ist, bevor sie gelesen wird.</summary>
internal sealed record InputFacts
{
    public string? FileName { get; init; }
    public string? Sender { get; init; }
    public string? Subject { get; init; }
    public required DateTimeOffset ReceivedAt { get; init; }
    public required string RunId { get; init; }
    public required NamedRef Automation { get; init; }

    /// <summary>Weitere Felder, etwa aus der Adresse eines Aufrufs; der Inhalt der Eingabe geht vor.</summary>
    public IReadOnlyDictionary<string, string> Extra { get; init; } = new Dictionary<string, string>();
}

/// <summary>Ein Druckauftrag, wie er eingereicht wird. Steht vor dem ersten Druck vollständig fest.</summary>
internal sealed record PlannedJob
{
    /// <summary>Nummer des Schritts ab 0.</summary>
    public required int Step { get; init; }

    /// <summary>Datensatz ab 1, mit dem der Auftrag beginnt.</summary>
    public required int FirstRecord { get; init; }

    public required NamedRef Template { get; init; }
    public string? Printer { get; init; }
    public required int Quantity { get; init; }
    public required int Copies { get; init; }
    public required string JobName { get; init; }
    public required IReadOnlyList<IReadOnlyDictionary<string, string>> Records { get; init; }

    /// <summary>Nummern der Datensätze ab 1, zu <see cref="Records"/>.</summary>
    public required IReadOnlyList<int> Numbers { get; init; }

    /// <summary>Etiketten ohne Kopien.</summary>
    public int Labels => (int)Math.Min(int.MaxValue, (long)Quantity * Records.Count);

    public PrintRequest ToRequest(NamedRef automation, string idempotencyKey, string? sender) => new()
    {
        Template = Template.Id, Printer = Printer, Quantity = Quantity, Copies = Copies, JobName = JobName, Source = PrintSource.Automation, Origin = new PrintOriginRef("trigger", automation.Id, automation.Name),
        Values = Records.Count == 1 ? Records[0] : new Dictionary<string, string>(), Records = Records.Count == 1 ? null : Records, IdempotencyKey = idempotencyKey, Computer = Cut(sender, 100),
    };

    /// <summary>
    /// Fehler des Drucks, bezogen auf die Datensätze der Eingabe: Der Druck zählt die Etiketten seines Auftrags, der Mensch die Zeilen seiner Datei.
    /// </summary>
    public IReadOnlyList<RecordError> Locate(ApiException error)
    {
        // „Diesen Eintrag gibt es nicht“ sagt im Verlauf niemandem, was fehlt. Die Vorlage gab es eben noch, also ist es der Drucker.
        if (error.Code == CommonErrors.NotFound.Code && Printer is not null) error = AutomationErrors.PrinterUnknown.With(("name", Printer));
        var byRecord = new SortedDictionary<int, Dictionary<string, IReadOnlyList<FieldError>>>();
        foreach (var (field, errors) in error.Fields ?? new Dictionary<string, IReadOnlyList<FieldError>>())
        {
            var end = field.StartsWith("records[", StringComparison.Ordinal) ? field.IndexOf("].", StringComparison.Ordinal) : -1;
            var index = end > 0 && int.TryParse(field.AsSpan(8, end - 8), CultureInfo.InvariantCulture, out var at) && at < Numbers.Count ? at : 0;
            if (!byRecord.TryGetValue(Numbers[index], out var fields)) byRecord[Numbers[index]] = fields = [];
            fields[end > 0 ? field[(end + 2)..] : field.StartsWith("values.", StringComparison.Ordinal) ? field[7..] : field] = errors;
        }
        if (byRecord.Count == 0) return [new RecordError(FirstRecord, Step, At(FirstRecord, error.Fields))];
        return [.. byRecord.Select(r => new RecordError(r.Key, Step, At(r.Key, r.Value)))];

        ApiException At(int record, IReadOnlyDictionary<string, IReadOnlyList<FieldError>>? fields) =>
            new(error.Status, error.Code, error.Key, new Dictionary<string, object?>(error.Args) { ["record"] = record, ["step"] = Step + 1 }, error) { Fields = fields };
    }

    private static string? Cut(string? text, int max) => text?.Length > max ? text[..max] : text;
}

/// <summary>Alle Druckaufträge einer Eingabe.</summary>
/// <param name="Jobs">Aufträge in ihrer Reihenfolge.</param>
/// <param name="Records">Gelesene Datensätze.</param>
/// <param name="Skipped">Datensätze ohne Druck.</param>
/// <param name="First">Felder des ersten Datensatzes; die Rückmeldung kann sie nennen.</param>
internal sealed record PrintPlan(IReadOnlyList<PlannedJob> Jobs, int Records, int Skipped, IReadOnlyDictionary<string, string> First)
{
    /// <summary>Name der Automatik, als der Plan entstand; er steht in jedem ihrer Druckaufträge.</summary>
    public string? Automation { get; init; }
}

/// <summary>Fehler bei einem bestimmten Datensatz.</summary>
/// <param name="Record">Nummer ab 1.</param>
/// <param name="Step">Schritt ab 0, wenn bekannt.</param>
/// <param name="Error">Fehler.</param>
internal sealed record RecordError(int Record, int? Step, ApiException Error);

/// <summary>Macht aus gelesenen Datensätzen Druckaufträge. Prüft und rechnet nur; gedruckt wird woanders.</summary>
internal sealed class Planner(ISettings settings, Clock clock, PrintFormService? forms = null, IReplacements? replacements = null, LibraryService? library = null)
{
    /// <summary>Druckaufträge je Eingabe.</summary>
    public const int MaxJobs = 5000;

    /// <summary>
    /// Plant eine Eingabe. Mit <paramref name="errors"/> laufen Fehler eines Datensatzes dort auf und die übrigen werden trotzdem geplant
    /// (Vorschau); sonst bricht der erste Fehler ab, denn eine halbe Eingabe wird nie gedruckt.
    /// </summary>
    public async Task<PrintPlan> PlanAsync(IAccess access, AutomationDefinition definition, InputData input, InputFacts facts, CancellationToken ct, List<RecordError>? errors = null)
    {
        var general = await settings.GetAsync<GeneralSettings>(ct);
        var culture = general.LabelCulture();
        var values = new ValueResolver(replacements, culture, TimeZoneInfo.ConvertTime(clock.Now, general.Zone()), definition.Format.Numbers, ct);
        var system = System(facts, general, culture, input.Records.Count);
        var jobs = new List<Draft>();
        var last = new Dictionary<string, Draft>(StringComparer.OrdinalIgnoreCase);
        var known = new Dictionary<string, Form>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        for (var i = 0; i < input.Records.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var number = i + 1;
            system[SystemFields.Record] = number.ToString(CultureInfo.InvariantCulture);
            var record = new LayeredValues(input.Records[i], system);
            var step = -1;
            try
            {
                var matched = false;
                for (step = 0; step < definition.Steps.Count; step++)
                {
                    if (!values.Matches(definition.Steps[step], record)) continue;
                    matched = true;
                    await AddAsync(definition.Steps[step], step, number, record);
                    if (!definition.AllSteps) break;
                }
                if (matched) continue;
                step = -1;
                if (!definition.SkipUnmatched) throw AutomationErrors.NothingMatches.Error();
                skipped++;
            }
            catch (ApiException ex)
            {
                var error = At(ex, number, step < 0 ? null : step);
                if (errors is null) throw error;
                if (errors.Count < 100) errors.Add(new RecordError(number, step < 0 ? null : step, error));
            }
        }
        var first = input.Records.Count > 0 ? input.Records[0] : new Dictionary<string, string>();
        return new PrintPlan([.. jobs.Select(j => j.ToJob())], input.Records.Count, skipped, new Dictionary<string, string>(first, StringComparer.OrdinalIgnoreCase));

        async Task AddAsync(PrintStep step, int index, int number, LayeredValues record)
        {
            var quantity = step.Quantity is null ? 1 : await values.WholeAsync(step.Quantity, record, "automation.quantity", 0, 100_000);
            if (quantity == 0)
            {
                skipped++;
                return;
            }
            var copies = step.Copies is null ? 1 : await values.WholeAsync(step.Copies, record, "printing.field.copies", 1, 9999);
            var name = await values.ResolveAsync(step.Template, record);
            if (name.Length == 0) throw AutomationErrors.TemplateMissing.Error();
            if (!known.TryGetValue(name, out var form)) known[name] = form = await FormAsync(access, name, ct);
            var printer = step.Printer is null ? null : await values.ResolveAsync(step.Printer, record);
            if (string.IsNullOrEmpty(printer)) printer = null;
            var jobName = step.JobName is null ? "" : await values.ResolveAsync(step.JobName, record);
            if (jobName.Length == 0) jobName = facts.FileName is null ? facts.Automation.Name : $"{facts.Automation.Name} · {facts.FileName}";

            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (field, rule) in step.Values) fields[form.Canonical(field)] = await values.ResolveAsync(rule, record);
            if (step.MatchNames)
            {
                foreach (var field in form.Fields.Where(f => !fields.ContainsKey(f.Name)))
                {
                    if (Named(record, field.Name) is { } value) fields[field.Name] = value.Trim();
                }
            }
            if (step.CutValues) foreach (var field in form.Fields) if (field.MaxLength is { } max && fields.TryGetValue(field.Name, out var value)) fields[field.Name] = ValueResolver.Cut(value, max);

            var key = (index, form.Template.Id, printer?.ToUpperInvariant(), quantity, copies, jobName);
            var lane = printer ?? form.PrinterId ?? form.Template.Id;
            // Nur der zuletzt geplante Auftrag desselben Druckers wächst weiter: So bleibt je Drucker die Reihenfolge der Eingabe erhalten.
            if (step.Combine && last.TryGetValue(lane, out var open) && open.Key == key && open.Records.Count < InputReader.MaxRecords) open.Add(fields, number);
            else
            {
                if (jobs.Count >= MaxJobs) throw AutomationErrors.TooManyRecords.With(("max", MaxJobs));
                jobs.Add(last[lane] = new Draft(key, number, form.Template, printer, [fields], [number]));
            }
        }
    }

    /// <summary>Angaben des Servers zu einer Eingabe.</summary>
    public static Dictionary<string, string> System(InputFacts facts, GeneralSettings general, CultureInfo culture, int records)
    {
        var received = TimeZoneInfo.ConvertTime(facts.ReceivedAt, general.Zone());
        var system = new Dictionary<string, string>(facts.Extra, StringComparer.OrdinalIgnoreCase)
        {
            [SystemFields.File] = facts.FileName ?? "",
            [SystemFields.Sender] = facts.Sender ?? "",
            [SystemFields.Subject] = facts.Subject ?? "",
            [SystemFields.Now] = received.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            [SystemFields.Date] = received.ToString("d", culture),
            [SystemFields.Time] = received.ToString("t", culture),
            [SystemFields.Run] = facts.RunId,
            [SystemFields.Automation] = facts.Automation.Name,
            [SystemFields.Record] = "1",
            [SystemFields.Records] = records.ToString(CultureInfo.InvariantCulture),
        };
        return system;
    }

    /// <summary>Gleichnamiges Feld; bei verschachtelten Eingaben genügt der letzte Teil des Namens, wenn er nur einmal vorkommt.</summary>
    public static string? Named(IReadOnlyDictionary<string, string> record, string name)
    {
        if (record.TryGetValue(name, out var value)) return value;
        string? found = null;
        foreach (var key in record.Keys)
        {
            if (key.Length <= name.Length || key[^(name.Length + 1)] is not ('.' or '@') || !key.EndsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (found is not null) return null;
            found = record[key];
        }
        return found;
    }

    private async Task<Form> FormAsync(IAccess access, string template, CancellationToken ct)
    {
        if (forms is null) return new Form(new NamedRef(template, template), null, []);
        try
        {
            var form = await forms.GetAsync(access, template, null, ct);
            return new Form(form.Template, form.PrinterId, form.Fields);
        }
        catch (ApiException ex) when (ex.Code == CommonErrors.NotFound.Code)
        {
            // Ein Mensch erfährt nichts von Entwürfen, die er nicht sehen darf. Hier liest die Meldung, wer die Automatik betreut: „gibt es nicht“ wäre eine falsche Spur.
            throw (library is null ? null : await library.HiddenProblemAsync(access, template, ct)) ?? AutomationErrors.TemplateUnknown.With(("name", template));
        }
    }

    private static ApiException At(ApiException error, int record, int? step)
    {
        var args = new Dictionary<string, object?>(error.Args) { ["record"] = record };
        if (step is not null) args["step"] = step + 1;
        return new ApiException(error.Status, error.Code, error.Key, args, error) { Fields = error.Fields };
    }

    private sealed record Form(NamedRef Template, string? PrinterId, IReadOnlyList<PrintField> Fields)
    {
        public string Canonical(string name) => Fields.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Name ?? name;
    }

    private sealed record Draft((int Step, string TemplateId, string? Printer, int Quantity, int Copies, string JobName) Key, int FirstRecord, NamedRef Template, string? Printer, List<IReadOnlyDictionary<string, string>> Records, List<int> Numbers)
    {
        public void Add(IReadOnlyDictionary<string, string> values, int number)
        {
            Records.Add(values);
            Numbers.Add(number);
        }

        public PlannedJob ToJob() => new()
        {
            Step = Key.Step, FirstRecord = FirstRecord, Template = Template, Printer = Printer, Quantity = Key.Quantity, Copies = Key.Copies, JobName = Key.JobName.Length > 200 ? Key.JobName[..200] : Key.JobName, Records = Records, Numbers = Numbers,
        };
    }
}
