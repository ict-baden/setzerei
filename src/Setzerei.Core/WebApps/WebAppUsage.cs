// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Security;

namespace Setzerei.Core.WebApps;

/// <summary>Welche Web-Anwendungen und Arbeitsplätze etwas verwenden, im Entwurf oder im veröffentlichten Stand.</summary>
internal sealed class WebAppUsage(Db db) : IUsageSource
{
    /// <inheritdoc/>
    public async Task<IReadOnlyList<UsagePlace>> OfAsync(IReadOnlyList<UsageSubject> subjects, CancellationToken ct = default)
    {
        if (subjects.All(s => s.Kind == UsageKind.Replacement)) return [];
        var (apps, members, stations) = await db.ReadAsync(async r => (
            await r.QueryAsync<AppRow>("SELECT * FROM webapps_apps"),
            (await r.QueryAsync<MemberRow>("SELECT * FROM webapps_members WHERE printer_ids <> '[]'")).ToLookup(m => m.AppId, StringComparer.Ordinal),
            await r.QueryAsync<StationRow>("SELECT * FROM webapps_stations")), ct);
        var places = new List<UsagePlace>();
        foreach (var app in apps)
        {
            WebAppDefinition[] definitions = app.PublishedDefinition is { } published ? [app.DraftDefinition, published] : [app.DraftDefinition];
            var own = members[app.Id].SelectMany(m => m.Printers).ToHashSet(StringComparer.Ordinal);
            foreach (var via in subjects.SelectMany(s => definitions.Select(d => Via(s, d) ?? (s.Kind == UsageKind.Printer && own.Contains(s.Id) ? UsageVia.Direct : null)))) if (via is { } found) places.Add(new UsagePlace("webApp", app.Id, app.Name, found) { Permission = Permissions.WebAppsView });
        }
        var printers = subjects.Where(s => s.Kind == UsageKind.Printer).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        places.AddRange(stations.Where(s => SetzereiJson.ReadList(s.PrinterIds).Any(printers.Contains)).Select(s => new UsagePlace("station", s.Id, s.Name, UsageVia.Direct) { Permission = Permissions.WebAppsStations }));
        return places;
    }

    private static UsageVia? Via(UsageSubject subject, WebAppDefinition definition) => subject.Kind switch
    {
        UsageKind.File => definition.Sources.Any(s => s.Kind == WebAppSourceKind.File && s.Id == subject.Id) ? UsageVia.Direct
            : definition.Sources.Any(s => s.Kind == WebAppSourceKind.Folder && (s.Subfolders ? subject.Within.Contains(s.Id) : subject.Within.FirstOrDefault() == s.Id)) && subject.Name.EndsWith(LibraryNames.TemplateExtension, StringComparison.OrdinalIgnoreCase) ? UsageVia.Group : null,
        UsageKind.Folder => definition.Sources.Any(s => s.Kind == WebAppSourceKind.Folder && s.Id == subject.Id) ? UsageVia.Direct : null,
        UsageKind.Printer => definition.Printers.PrinterIds.Contains(subject.Id) || definition.Printers.DefaultId == subject.Id ? UsageVia.Direct : subject.Within.Any(definition.Printers.GroupIds.Contains) ? UsageVia.Group : null,
        UsageKind.Connection => definition.Fields.Any(f => f.Lookup?.ConnectionId == subject.Id) || definition.Records?.ConnectionId == subject.Id ? UsageVia.Direct : null,
        _ => null,
    };
}
