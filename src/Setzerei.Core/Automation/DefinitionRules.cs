// SPDX-License-Identifier: MIT
using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Plakette.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Automation;

/// <summary>
/// Regeln für den Inhalt einer Automatik, soweit sie sich ohne Datenbank prüfen lassen. Ein Entwurf darf Lücken haben; aktivieren lässt sich nur
/// ein vollständiger. Feldnamen entsprechen der API, damit die Oberfläche den Fehler am Feld zeigt.
/// </summary>
internal static class DefinitionRules
{
    /// <summary>Drucke je Automatik.</summary>
    public const int MaxSteps = 50;

    private const int MaxText = 4000;

    /// <summary>Grenzen, die auch ein Entwurf einhält; wirft 422.</summary>
    public static void RequireSane(AutomationDefinition definition)
    {
        var v = new Validation();
        NullGuard.Check("", definition, v);
        v.ThrowIfInvalid();
        if (SetzereiJson.Write(definition).Length > 512 * 1024) v.Add("definition", "common.tooLong", ("max", 512 * 1024));
        if (definition.Steps.Count > MaxSteps) v.Add("steps", "common.tooMany", ("max", MaxSteps));
        v.ThrowIfInvalid();
    }

    /// <summary>Alles, was vor dem Aktivieren noch fehlt oder falsch ist.</summary>
    public static void Check(AutomationDefinition definition, AutomationAccessSettings access, Validation v)
    {
        CheckSource(definition.Source, access, v);
        Format(definition.Format, v);
        if (definition.Source.Kind == SourceKind.Schedule && definition.Source.Schedule?.ConnectionId is null && definition.Format.Kind != InputFormat.None) v.Add("format.kind", "automation.formatForSchedule");
        if (definition.Steps.Count == 0) v.Add("steps", "automation.stepRequired");
        for (var i = 0; i < definition.Steps.Count; i++) Step(definition.Steps[i], definition.Format.Numbers, $"steps[{i}]", v);
        v.Range("attempts", definition.Attempts, 1, 20);
        v.Range("repeatHours", definition.RepeatHours, 1, 24 * 90);
        Reply(definition, access, v);
        if (definition.RunAs is not { Id.Length: > 0, Kind: PrincipalKind.User or PrincipalKind.ApiClient }) v.Add("runAs", "common.required");
    }

    /// <summary>Nur die Quelle.</summary>
    public static void CheckSource(SourceDefinition source, AutomationAccessSettings access, Validation v)
    {
        switch (source.Kind)
        {
            case SourceKind.Folder:
                var folder = source.Folder ?? new FolderSource();
                Folder(folder.Root, folder.Path, "source.folder", access, v);
                v.Required("source.folder.pattern", folder.Pattern);
                if (ServerFolders.Patterns(folder.Pattern).Any(p => p.IndexOfAny(['/', '\\', ':']) >= 0)) v.Add("source.folder.pattern", "automation.patternInvalid");
                v.Range("source.folder.settleSeconds", folder.SettleSeconds, 0, 3600);
                v.Range("source.folder.pollSeconds", folder.PollSeconds, 1, 3600);
                if (folder.Afterwards == FileAfterwards.Move) FolderName("source.folder.doneFolder", folder.DoneFolder, v);
                FolderName("source.folder.errorFolder", folder.ErrorFolder, v);
                if (folder.Afterwards == FileAfterwards.Move && folder.DoneFolder.Trim().Equals(folder.ErrorFolder.Trim(), StringComparison.OrdinalIgnoreCase)) v.Add("source.folder.errorFolder", "automation.foldersEqual");
                break;
            case SourceKind.Http:
                NetworkList("source.http.networks", source.Http?.Networks ?? [], v);
                break;
            case SourceKind.Tcp:
                var tcp = source.Tcp ?? new TcpSource();
                v.Range("source.tcp.port", tcp.Port, access.TcpFrom, access.TcpTo);
                NetworkList("source.tcp.networks", tcp.Networks, v);
                if (tcp.End == MessageEnd.Text && string.IsNullOrEmpty(SpecialCharacters.Decode(tcp.EndText))) v.Add("source.tcp.endText", "common.required");
                if (tcp.End == MessageEnd.Length) v.Range("source.tcp.length", tcp.Length, 1, 1024 * 1024);
                if (tcp.End == MessageEnd.Idle) v.Range("source.tcp.idleMilliseconds", tcp.IdleMilliseconds, 50, 60_000);
                break;
            case SourceKind.Database:
                var table = source.Database ?? new DatabaseTableSource();
                v.Required("source.database.connectionId", table.ConnectionId);
                v.Required("source.database.table", table.Table, 300);
                v.Required("source.database.keyColumn", table.KeyColumn);
                v.Range("source.database.pollSeconds", table.PollSeconds, 1, 86_400);
                if (table.Selection == RowSelection.Flag)
                {
                    v.Required("source.database.flagColumn", table.FlagColumn);
                    if (table.FlagDone == table.FlagNew) v.Add("source.database.flagDone", "automation.flagSame");
                    if (table.FlagFailed == table.FlagNew) v.Add("source.database.flagFailed", "automation.flagSame");
                }
                break;
            case SourceKind.Schedule:
                Schedule(source.Schedule ?? new ScheduleSource(), v);
                break;
            case SourceKind.Mail:
                Mail(source.Mail ?? new MailSource(), access, v);
                break;
        }
    }

    private static void Schedule(ScheduleSource schedule, Validation v)
    {
        if (schedule.Kind == ScheduleKind.Interval) v.Range("source.schedule.minutes", schedule.Minutes, 1, 60 * 24 * 7);
        else if (schedule.Times.Count == 0) v.Add("source.schedule.times", "common.required");
        else if (schedule.Times.Count > 96) v.Add("source.schedule.times", "common.tooMany", ("max", 96));
        else if (schedule.Times.FirstOrDefault(t => !Schedules.TryTime(t, out _)) is { } wrong) v.Add("source.schedule.times", "automation.timeInvalid", ("value", wrong));
        if (schedule.ConnectionId is not null) v.Required("source.schedule.table", schedule.Table, 300);
    }

    private static void Mail(MailSource mail, AutomationAccessSettings access, Validation v)
    {
        v.Required("source.mail.host", mail.Host, 253);
        v.Range("source.mail.port", mail.Port, 1, 65_535);
        if (!string.IsNullOrWhiteSpace(mail.Host) && mail.Port is >= 1 and <= 65_535 && !MailServers.Allows(access.MailServers, mail.Host, mail.Port))
        {
            v.Add("source.mail.host", "automation.mailServerNotAllowed", ("server", MailServers.Text(mail.Host, mail.Port)));
        }
        v.Required("source.mail.userName", mail.UserName);
        v.Required("source.mail.folder", mail.Folder);
        v.Range("source.mail.pollSeconds", mail.PollSeconds, 10, 86_400);
        // Jeder kann eine Mail schicken; ohne Absender druckte die Automatik für alle.
        if (mail.Senders.Count == 0) v.Add("source.mail.senders", "common.required");
        else if (mail.Senders.Count > 100) v.Add("source.mail.senders", "common.tooMany", ("max", 100));
        else if (mail.Senders.FirstOrDefault(s => !(s.StartsWith('@') ? s.Length > 1 && MailAddressText.IsValid("x" + s) : MailAddressText.IsValid(s))) is { } wrong) v.Add("source.mail.senders", "automation.senderInvalid", ("value", wrong));
        if (mail.Content == MailContent.Attachments) v.Required("source.mail.pattern", mail.Pattern);
        if (mail.Afterwards == MailAfterwards.Move) v.Required("source.mail.moveTo", mail.MoveTo);
        // Das Kennwort ginge sonst im Klartext durchs Netz.
        if (mail.Security == MailSecurity.None && !IsLocal(mail.Host)) v.Add("source.mail.security", "mail.passwordNeedsEncryption");
    }

    /// <summary>Dieser Rechner.</summary>
    public static bool IsLocal(string host) => host.Trim() is var name && (name.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (System.Net.IPAddress.TryParse(name, out var ip) && System.Net.IPAddress.IsLoopback(ip)));

    private static void Format(FormatDefinition format, Validation v)
    {
        v.Range("format.startRow", format.StartRow, 1, 100_000);
        switch (format.Kind)
        {
            case InputFormat.Csv:
                if (format.Delimiter != "\\t" && (format.Delimiter.Length != 1 || format.Delimiter[0] is '\r' or '\n')) v.Add("format.delimiter", "variables.delimiterInvalid");
                if (format.Qualifier.Length > 1) v.Add("format.qualifier", "variables.delimiterInvalid");
                break;
            case InputFormat.Fixed:
                if (format.Columns.Count == 0) v.Add("format.columns", "common.required");
                for (var i = 0; i < format.Columns.Count; i++)
                {
                    v.Range($"format.columns[{i}].from", format.Columns[i].From, 1, 100_000);
                    v.Range($"format.columns[{i}].length", format.Columns[i].Length, 1, 100_000);
                }
                Names(format.Columns.Select(c => c.Name), "format.columns", v);
                break;
            case InputFormat.Text:
                if (format.Split is TextSplit.Separator or TextSplit.StartsWith && string.IsNullOrEmpty(format.SplitText)) v.Add("format.splitText", "common.required");
                if (format.Fields.Count == 0) v.Add("format.fields", "common.required");
                Names(format.Fields.Select(f => f.Name), "format.fields", v);
                for (var i = 0; i < format.Fields.Count; i++) Field(format.Fields[i], $"format.fields[{i}]", v);
                break;
        }
        if (format.Columns.Count > InputReader.MaxFields) v.Add("format.columns", "common.tooMany", ("max", InputReader.MaxFields));
        if (format.Fields.Count > InputReader.MaxFields) v.Add("format.fields", "common.tooMany", ("max", InputReader.MaxFields));
    }

    private static void Field(TextField field, string path, Validation v)
    {
        switch (field.Find)
        {
            case TextFind.Position:
                v.Range($"{path}.line", field.Line, 1, 100_000);
                v.Range($"{path}.from", field.From, 1, 100_000);
                v.Range($"{path}.length", field.Length, 0, 100_000);
                break;
            case TextFind.Between:
                if (string.IsNullOrEmpty(field.After)) v.Add($"{path}.after", "common.required");
                break;
            default:
                var pattern = v.Required($"{path}.pattern", field.Pattern, 1000);
                try
                {
                    _ = Regex.IsMatch("", pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                }
                catch (ArgumentException ex)
                {
                    v.Add($"{path}.pattern", "automation.regexInvalid", ("detail", ex.Message));
                }
                catch (RegexMatchTimeoutException)
                {
                    v.Add($"{path}.pattern", "automation.tooSlow");
                }
                break;
        }
    }

    private static void Names(IEnumerable<string> names, string path, Validation v)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        foreach (var name in names)
        {
            var clean = v.Required($"{path}[{i}].name", name, 100);
            if (clean.Length > 0 && !seen.Add(clean)) v.Add($"{path}[{i}].name", "automation.nameTwice");
            if (clean.IndexOfAny(['{', '}', '[', ']']) >= 0 || clean.StartsWith('$')) v.Add($"{path}[{i}].name", "automation.nameInvalid");
            i++;
        }
    }

    private static void Step(PrintStep step, NumberStyle numbers, string path, Validation v)
    {
        v.Text($"{path}.name", step.Name, 100);
        if (step.Conditions.Count > 20) v.Add($"{path}.conditions", "common.tooMany", ("max", 20));
        for (var i = 0; i < step.Conditions.Count; i++)
        {
            v.Required($"{path}.conditions[{i}].field", step.Conditions[i].Field, 300);
            if (step.Conditions[i].Value.Length > 1000) v.Add($"{path}.conditions[{i}].value", "common.tooLong", ("max", 1000));
            else if (numbers == NumberStyle.Auto && step.Conditions[i].Operator is ConditionOperator.Greater or ConditionOperator.Less && Numbers.Read(step.Conditions[i].Value, numbers, out _) == NumberText.Ambiguous)
            {
                v.Add($"{path}.conditions[{i}].value", "automation.numberAmbiguous", ("field", step.Conditions[i].Field), ("value", step.Conditions[i].Value));
            }
        }
        if (step.Template.Source.Trim().Length == 0) v.Add($"{path}.template", "common.required");
        Value(step.Template, $"{path}.template", v);
        Value(step.Printer, $"{path}.printer", v);
        Value(step.Quantity, $"{path}.quantity", v);
        Value(step.Copies, $"{path}.copies", v);
        Value(step.JobName, $"{path}.jobName", v);
        if (step.Values.Count > 500) v.Add($"{path}.values", "common.tooMany", ("max", 500));
        foreach (var (name, rule) in step.Values) Value(rule, $"{path}.values.{name}", v);
        if (FixedNumber(step.Quantity) is { } quantity) v.Range($"{path}.quantity", quantity, 0, 100_000);
        if (FixedNumber(step.Copies) is { } copies) v.Range($"{path}.copies", copies, 1, 9999);
    }

    private static long? FixedNumber(ValueRule? rule) => rule is { Kind: ValueKind.Text } && FieldText.IsValid(rule.Source) && FieldText.Fields(rule.Source).Count == 0 && rule.Source.Trim().Length > 0
        ? long.TryParse(rule.Source.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : -1 : null;

    private static void Value(ValueRule? rule, string path, Validation v)
    {
        if (rule is null) return;
        if (rule.Source.Length > MaxText) v.Add(path, "common.tooLong", ("max", MaxText));
        if (rule.MaxLength is { } max) v.Range(path, max, 1, 100_000);
        if (rule.WhenEmpty?.Length > MaxText) v.Add(path, "common.tooLong", ("max", MaxText));
        switch (rule.Kind)
        {
            case ValueKind.Field:
                if (rule.Source.Trim().Length == 0) v.Add(path, "automation.fieldRequired");
                break;
            case ValueKind.Text:
                if (!FieldText.IsValid(rule.Source)) v.Add(path, "automation.bracesInvalid");
                break;
            default:
                if (FieldFormula.Parse(rule.Source).Error is { } error) v.Add(path, "automation.formulaInvalid", ("detail", error));
                break;
        }
    }

    private static void Reply(AutomationDefinition definition, AutomationAccessSettings access, Validation v)
    {
        var reply = definition.Reply;
        if (definition.Answers) v.Range("reply.timeoutSeconds", reply.TimeoutSeconds, 1, 300);
        if (reply.Text is { } text)
        {
            Braces("reply.text.success", text.Success, v);
            Braces("reply.text.failure", text.Failure, v);
        }
        if (reply.File is { } file)
        {
            Folder(file.Root, file.Path, "reply.file", access, v);
            v.Required("reply.file.name", file.Name);
            Braces("reply.file.name", file.Name, v);
            Braces("reply.file.content", file.Content, v);
            if (definition.Source is { Kind: SourceKind.Folder, Folder: { } folder } && ServerFolders.Same(Path.Join(file.Root, file.Path), Path.Join(folder.Root, folder.Path))) v.Add("reply.file.path", "automation.replyIntoSource");
        }
        if (reply.Database is { } database)
        {
            v.Required("reply.database.connectionId", database.ConnectionId);
            v.Required("reply.database.table", database.Table, 300);
            if (database.Values.Count == 0) v.Add("reply.database.values", "common.required");
            if (database.Values.Count > 200) v.Add("reply.database.values", "common.tooMany", ("max", 200));
            foreach (var (column, value) in database.Values)
            {
                if (string.IsNullOrWhiteSpace(column)) v.Add("reply.database.values", "common.required");
                Braces($"reply.database.values.{column}", value, v);
            }
            if (!string.IsNullOrEmpty(database.KeyColumn))
            {
                v.Required("reply.database.keyValue", database.KeyValue, MaxText);
                Braces("reply.database.keyValue", database.KeyValue, v);
            }
        }
        if (reply.Webhook is { } webhook) v.Required("reply.webhook.webhookId", webhook.WebhookId);
        if (reply.Log is { } log)
        {
            v.Required("reply.log.text", log.Text, 500);
            Braces("reply.log.text", log.Text, v);
            Braces("reply.log.details", log.Details, v);
        }
    }

    private static void Braces(string field, string? text, Validation v)
    {
        if (text?.Length > MaxText) v.Add(field, "common.tooLong", ("max", MaxText));
        if (!FieldText.IsValid(text)) v.Add(field, "automation.bracesInvalid");
    }

    private static void Folder(string root, string path, string field, AutomationAccessSettings access, Validation v)
    {
        if (root.Length == 0) v.Add($"{field}.root", "common.required");
        else if (!access.Folders.Any(f => ServerFolders.Same(f, root))) v.Add($"{field}.root", "automation.folderNotAllowed", ("path", root));
        if (!ServerFolders.IsRelative(path)) v.Add($"{field}.path", "automation.pathInvalid");
    }

    private static void FolderName(string field, string name, Validation v)
    {
        if (string.IsNullOrWhiteSpace(name)) v.Add(field, "common.required");
        else if (!ServerFolders.IsName(name.Trim())) v.Add(field, "automation.pathInvalid");
    }

    private static void NetworkList(string field, IReadOnlyList<string> networks, Validation v)
    {
        if (networks.Count > 100) v.Add(field, "common.tooMany", ("max", 100));
        if (networks.FirstOrDefault(n => !Networks.IsValid(n)) is { } wrong) v.Add(field, "common.networkInvalid", ("value", wrong));
    }

    /// <summary>Alle Regeln eines Schritts mit dem Feld, zu dem sie gehören.</summary>
    public static IEnumerable<(string Field, ValueRule Rule)> Rules(PrintStep step) =>
        new (string, ValueRule?)[] { ("template", step.Template), ("printer", step.Printer), ("quantity", step.Quantity), ("copies", step.Copies), ("jobName", step.JobName) }.Where(r => r.Item2 is not null).Select(r => (r.Item1, r.Item2!))
            .Concat(step.Values.Select(v => ($"values.{v.Key}", v.Value)));

    /// <summary>Text, der bei jeder Eingabe derselbe ist; sonst <c>null</c>.</summary>
    public static string? Fixed(ValueRule? rule) =>
        rule is { Kind: ValueKind.Text, Replacements: null or "" } && FieldText.IsValid(rule.Source) && FieldText.Fields(rule.Source).Count == 0 ? FieldText.Render(rule.Source, new Dictionary<string, string>()).Trim() : null;
}

/// <summary>
/// Findet <c>null</c>, wo das Modell keines kennt. JSON erlaubt es, der Rest des Programms verlässt sich darauf, dass es nicht vorkommt.
/// </summary>
internal static class NullGuard
{
    private static readonly ConcurrentDictionary<Type, (PropertyInfo Property, bool Nullable, string Name)[]> Properties = new();

    /// <summary>Meldet jede fehlende Angabe mit ihrem Weg.</summary>
    public static void Check(string path, object value, Validation v)
    {
        if (value is string || value.GetType().IsPrimitive || value.GetType().IsEnum) return;
        if (value is IDictionary map)
        {
            foreach (DictionaryEntry entry in map)
            {
                if (entry.Value is null) v.Add($"{path}.{entry.Key}", "common.required");
                else Check($"{path}.{entry.Key}", entry.Value, v);
            }
            return;
        }
        if (value is IEnumerable list)
        {
            var i = 0;
            foreach (var item in list)
            {
                if (item is null) v.Add($"{path}[{i}]", "common.required");
                else Check($"{path}[{i}]", item, v);
                i++;
            }
            return;
        }
        foreach (var (property, nullable, name) in Properties.GetOrAdd(value.GetType(), Describe))
        {
            var inner = property.GetValue(value);
            var at = path.Length == 0 ? name : $"{path}.{name}";
            if (inner is not null) Check(at, inner, v);
            else if (!nullable) v.Add(at, "common.required");
        }
    }

    private static (PropertyInfo, bool, string)[] Describe(Type type)
    {
        var context = new NullabilityInfoContext();
        return [.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0 && p.CanWrite)
            .Select(p => (p, Nullable.GetUnderlyingType(p.PropertyType) is not null || (!p.PropertyType.IsValueType && context.Create(p).ReadState == NullabilityState.Nullable), char.ToLowerInvariant(p.Name[0]) + p.Name[1..]))];
    }
}
