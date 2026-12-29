// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using Plakette.Core.Model;
using Plakette.Core.Format;
using Setzerei.Core.Demo;
using Setzerei.Core.Library;
using Setzerei.Core.Security;

namespace Setzerei.Core.Clients;

/// <summary>
/// Arbeit über das Netzlaufwerk: Geräte mit eigenem Zugang, zwei daraus gespeicherte Fassungen, eine abgelehnte Datei, und Personen, die Ordner
/// beobachten und davon erfahren.
/// </summary>
public sealed class ClientsDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 250;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var drive = context.Get<DriveService>();
        var tree = (await context.Get<FolderService>().TreeAsync(context.System, ct)).Items.ToDictionary(f => f.Path, f => f.Id, StringComparer.Ordinal);
        var admin = await context.AsAsync(DemoAccounts.Administrator, ct);
        var greta = await context.AsAsync(DemoAccounts.Designer, ct);

        var watches = context.Get<WatchService>();
        await watches.SetAsync(admin, "folder", tree["Versand"], new WatchInput(false), ct);
        await watches.SetAsync(greta, "folder", tree["Lager"], new WatchInput(true), ct);
        await watches.SetAsync(greta, "folder", tree["Produktion/Qualitätssicherung"], new WatchInput(false), ct);
        var shipping = await context.Get<FileService>().FindAsync(admin, "Versand/Versandetikett.plakette", ct);
        await watches.SetAsync(await context.AsAsync(DemoAccounts.Operator, ct), "file", shipping.Id, new WatchInput(false), ct);

        var office = await DeviceAsync(admin, "Büro Verwaltung", "127.0.0.1", "Plakette");
        var desk = await DeviceAsync(greta, "Notebook Gestaltung", "127.0.0.1", "Microsoft-WebDAV-MiniRedir/10.0.26100");
        await context.Get<DeviceKeyService>().CreateAsync(greta, new DeviceKeyInput("Rechner im Musterraum"), ct);

        // Zweimal kurz nacheinander gespeichert ergibt eine Fassung.
        string[] export = ["Versand", "International", "Ausfuhretikett.plakette"];
        await EditAsync(desk, export, "Zolltarif / HS code", "Zolltarifnummer / HS code");
        await EditAsync(desk, export, "Wert / Value", "Warenwert / Value");
        await EditAsync(office, ["Lager", "Lagerplatz.plakette"], null, null);

        // Die Demo spricht die Sprache der Beispieldaten; sonst nennt ein Browser oder das Konto sie.
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de");
        // Kein Etikett: Das Programm meldet nur, dass es nicht geht. Der Grund steht unter „Mit Programmen verbinden“.
        try
        {
            await drive.SaveAsync(desk, ["Versand", "Paketliste.plakette"], Encoding.UTF8.GetBytes("Sendung;Gewicht\r\n340212345678901235;7,4\r\n"), DriveConditions.None, ct);
        }
        catch (ApiException)
        {
            // So gewollt.
        }

        async Task<DriveUser> DeviceAsync(IAccess access, string name, string address, string client)
        {
            var devices = context.Get<DeviceKeyService>();
            var created = await devices.CreateAsync(access, new DeviceKeyInput(name), ct);
            return new DriveUser(await devices.AuthenticateAsync(created.UserName, created.Key, address, client, ct));
        }

        async Task EditAsync(DriveUser user, string[] path, string? from, string? to)
        {
            var (_, bytes) = await drive.ReadAsync(user, path, content: true, ct);
            var document = LabelFile.Deserialize(Encoding.UTF8.GetString(bytes));
            foreach (var text in document.Labels.SelectMany(l => ItemTree.All(l)).Select(l => l.Item).OfType<TextItem>())
            {
                if (from is null) text.Bold = true;
                else if (text.Content == from) text.Content = to!;
            }
            await drive.SaveAsync(user, path, Encoding.UTF8.GetBytes(LabelFile.Serialize(document)), DriveConditions.None, ct);
        }
    }
}
