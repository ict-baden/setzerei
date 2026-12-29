// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;

namespace Setzerei.Core.Automation;

/// <summary>Welche Automatiken etwas verwenden, im Entwurf oder im aktiven Stand. Was erst die Daten nennen, lässt sich nicht vorhersagen.</summary>
internal sealed class AutomationUsage(Db db) : IUsageSource
{
    /// <inheritdoc/>
    public async Task<IReadOnlyList<UsagePlace>> OfAsync(IReadOnlyList<UsageSubject> subjects, CancellationToken ct = default)
    {
        var rows = await db.ReadAsync(r => r.QueryAsync<Row>("SELECT id, name, draft, active FROM automation_automations"), ct);
        var places = new List<UsagePlace>();
        foreach (var row in rows)
        {
            foreach (var definition in new[] { row.Draft, row.Active }.OfType<string>().Distinct(StringComparer.Ordinal).Select(SetzereiJson.Read<AutomationDefinition>).OfType<AutomationDefinition>())
            {
                foreach (var subject in subjects)
                {
                    if (References(subject.Kind, definition).Select(subject.Matches).Min() is { } via) places.Add(new UsagePlace("automation", row.Id, row.Name, via) { Permission = Permissions.AutomationView });
                }
            }
        }
        return places;
    }

    /// <summary>Kennungen und Namen, die in der Beschreibung fest stehen.</summary>
    private static IEnumerable<string?> References(UsageKind kind, AutomationDefinition definition) => kind switch
    {
        UsageKind.File => definition.Steps.Select(s => DefinitionRules.Fixed(s.Template)),
        UsageKind.Printer => definition.Steps.Select(s => DefinitionRules.Fixed(s.Printer)),
        UsageKind.Connection => [definition.Source.Database?.ConnectionId, definition.Source.Schedule?.ConnectionId, definition.Reply.Database?.ConnectionId],
        UsageKind.Replacement => definition.Steps.SelectMany(DefinitionRules.Rules).Select(r => r.Rule.Replacements),
        _ => [],
    };

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Draft { get; set; } = "{}";
        public string? Active { get; set; }
    }
}
