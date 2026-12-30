// SPDX-License-Identifier: MIT
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Setzerei.Core;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Commands;

/// <summary>Befehle der Konsole (ARCHITEKTUR.md Abschnitt 11). Rückgabe 0 = in Ordnung, 1 = gescheitert, 2 = falscher Aufruf.</summary>
internal static class CommandLine
{
    private const string Help = """
        Setzerei – Label-Print-Server

        Aufruf
          setzerei [Optionen]                          Server starten
          setzerei --demo                              Server mit Beispieldaten und simulierten Druckern, eigener Temp-Ordner
          setzerei admin reset-password [name]         neues Kennwort setzen, Sperre aufheben
                     [--generate]                        Kennwort erzeugen und anzeigen statt abfragen
                     [--make-administrator]              dem Konto die Administratorrolle geben
          setzerei audit verify                        Prüfkette des Systemverlaufs nachrechnen
          setzerei backup [--output datei]             SQLite im laufenden Betrieb sichern
                     [--include-key]                     Hauptschlüssel mit in die Sicherung legen
          setzerei restore <datei>                     Sicherung zurückspielen (Server vorher beenden)
          setzerei restore --after-pg-restore          PostgreSQL: Pflichtschritt nach pg_restore, vor dem Start der Server
          setzerei certificate create [--name host]…   selbst signiertes HTTPS-Zertifikat anlegen [--days 825]
          setzerei service install|uninstall           Windows-Dienst bzw. systemd-Einheit [--user konto, nur Linux]
          setzerei --version

        Optionen
          --data <ordner>            Datenordner
          --urls <a;b>               Adressen, z. B. http://127.0.0.1:9320 oder https://*:9443
          --database <art>           sqlite oder postgresql (Verbindung über SETZEREI_DATABASE_CONNECTION_STRING)
          --certificate <datei>      HTTPS-Zertifikat (PFX oder PEM), dazu --certificate-key <datei>
          --trusted-proxies <a;b>    Adressen der Reverse-Proxys, z. B. 10.0.0.5
          --log-level <stufe>        trace, debug, information, warning, error

        Dieselben Angaben gehen in setzerei.json im Datenordner und als SETZEREI_…; die Befehlszeile gilt zuerst.
        """;

    private static readonly string[] Switches = ["demo", "version", "help", "include-key", "make-administrator", "generate", "after-pg-restore"];

    /// <summary>Optionen mit Wert und ihre Entsprechung in <c>setzerei.json</c> (leer = nur für den Befehl).</summary>
    private static readonly Dictionary<string, string> Valued = new(StringComparer.Ordinal)
    {
        ["data"] = "", ["urls"] = "urls", ["database"] = "database.kind", ["certificate"] = "https.certificate", ["certificate-key"] = "https.key",
        ["trusted-proxies"] = "trustedProxies", ["log-level"] = "log.level", ["output"] = "", ["name"] = "", ["days"] = "", ["user"] = "",
    };

    /// <summary>Der Server als Dienst.</summary>
    internal static ServiceSetup Service { get; } = new()
    {
        Name = ServerHost.ServiceName, Unit = "setzerei", Description = "Setzerei – Label-Print-Server: Vorlagen, Drucker, Druck-API", State = "ictbaden/setzerei", DefaultFolder = DataFolder.DefaultPath(),
        Hint = folder => $"Einrichtungscode beim ersten Start: {Path.Combine(folder, SetupService.CodeFile)}",
    };

    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            var arguments = Arguments.Parse(args, Switches, Valued);
            if (arguments.Has("help"))
            {
                Console.WriteLine(Help);
                return 0;
            }
            if (arguments.Has("version"))
            {
                Console.WriteLine($"{ProductInfo.Name} {ProductInfo.Version}{(ProductInfo.Commit is null ? "" : $" ({ProductInfo.Commit})")}, Plakette {ProductInfo.PlaketteVersion}");
                return 0;
            }
            try
            {
                return await RunAsync(arguments);
            }
            finally
            {
                if (arguments.Words is [not "service", ..]) GiveBack(arguments);
            }
        }
        catch (Exception ex) when (ServiceEvents.Report(ServerHost.ServiceName, ex, ex is ConfigurationException or ApiException))
        {
            throw; // kommt nie vor: Report vermerkt nur und lässt die Behandlung unten entscheiden
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine($"{ex.Message} Aufruf und Optionen: setzerei --help");
            return 2;
        }
        catch (ConfigurationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (ApiException ex)
        {
            Console.Error.WriteLine(ex.Message);
            foreach (var (field, errors) in ex.Fields ?? new Dictionary<string, IReadOnlyList<FieldError>>())
            {
                foreach (var error in errors) Console.Error.WriteLine($"  {field}: {error.Key} {string.Join(", ", (error.Args ?? new Dictionary<string, object?>()).Select(a => $"{a.Key}={a.Value}"))}");
            }
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static Task<int> RunAsync(Arguments args) => args.Words switch
    {
        [] => ServeAsync(args),
        ["admin", "reset-password"] => ResetPasswordAsync(args, null),
        ["admin", "reset-password", var name] => ResetPasswordAsync(args, name),
        ["audit", "verify"] => VerifyAsync(args),
        ["backup"] => BackupAsync(args),
        ["restore", var file] => RestoreAsync(args, file),
        ["certificate", "create"] => Task.FromResult(CreateCertificate(args)),
        ["service", "install"] => Task.FromResult(Service.Install(Options(args).DataFolder, args.Value("user"), args.CheckAllUsed)),
        ["service", "uninstall"] => Task.FromResult(Service.Uninstall(args.CheckAllUsed)),
        ["restore"] when args.Has("after-pg-restore") => AfterPgRestoreAsync(args),
        ["restore"] => throw new UsageException("Zu restore fehlt die Datei der Sicherung."),
        _ => throw new UsageException($"Den Befehl „{string.Join(' ', args.Words)}“ gibt es nicht."),
    };

    /// <summary>Nach einem Befehl mit sudo: Was dabei im Datenordner entstanden ist, gehört wieder dem Dienst.</summary>
    private static void GiveBack(Arguments args)
    {
        try
        {
            UnixOwner.GiveBack(Options(args).DataFolder);
        }
        catch (ConfigurationException)
        {
            // daran ist schon der Befehl gescheitert
        }
    }

    private static SetzereiOptions Options(Arguments args) => Configuration.Load(args.Value("data"), args.Overrides);

    private static async Task<int> ServeAsync(Arguments args)
    {
        string? temporary = null;
        SetzereiOptions options;
        if (args.Has("demo"))
        {
            // Die Demo liest weder die eingerichtete Konfiguration noch die Umgebung: Sie darf nie echte Daten berühren.
            var folder = args.Value("data") ?? (temporary = Path.Combine(Path.GetTempPath(), $"setzerei-demo-{Environment.ProcessId}"));
            if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) throw new ConfigurationException($"Die Demo braucht einen leeren Ordner: {folder}");
            options = Configuration.Load(folder, args.Overrides, _ => null) with { Demo = true };
            if (!options.LoopbackOnly) throw new ConfigurationException("Die Demo hat bekannte Kennwörter und hört deshalb nur auf dem eigenen Rechner (127.0.0.1).");
            if (options.Database.Kind != DatabaseKind.Sqlite) throw new ConfigurationException("Die Demo läuft nur mit SQLite.");
        }
        else
        {
            options = Options(args);
        }
        args.CheckAllUsed();
        try
        {
            await using var app = ServerHost.Build(options);
            try
            {
                await app.StartAsync();
            }
            catch (IOException ex) when (ex.InnerException is Microsoft.AspNetCore.Connections.AddressInUseException)
            {
                throw new ConfigurationException($"Die Adresse ist schon belegt ({string.Join(", ", options.Urls)}). Läuft der Server bereits? Andere Adresse mit --urls.");
            }
            Announce(app, options);
            await app.WaitForShutdownAsync();
            return 0;
        }
        finally
        {
            if (temporary is not null) DeleteQuietly(temporary);
        }
    }

    private static void Announce(WebApplication app, SetzereiOptions options)
    {
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [.. options.Urls];
        app.Logger.LogInformation("Setzerei {Version} läuft: {Addresses}", ProductInfo.Version, string.Join(", ", addresses));
        if (options.Demo)
        {
            Console.WriteLine($"""

                Demo: {addresses.First()}   Beenden mit Strg+C, danach sind die Daten weg.
                Kennwort für alle Konten: {DemoAccounts.Password}
                  {DemoAccounts.Administrator,-8} Administrator
                  {DemoAccounts.Designer,-8} Gestalterin
                  {DemoAccounts.Approver,-8} Freigeber
                  {DemoAccounts.Operator,-8} Bedienerin, Ausweis am Arbeitsplatz: {WebAppsDemo.Badge}
                  {DemoAccounts.Viewer,-8} Betrachter

                """);
        }
        else if (app.Services.GetRequiredService<ServerStart>().SetupCode is { } code)
        {
            Console.WriteLine($"""

                Der Server ist noch nicht eingerichtet. Im Browser öffnen: {addresses.First()}
                Einrichtungscode: {code}

                """);
        }
    }

    private static async Task<int> ResetPasswordAsync(Arguments args, string? name)
    {
        var options = Options(args);
        var (generate, makeAdministrator) = (args.Has("generate"), args.Has("make-administrator"));
        args.CheckAllUsed();
        return await WithDatabaseAsync(options, async services =>
        {
            var users = services.GetRequiredService<UserService>();
            if (name is null)
            {
                var names = await users.AdministratorNamesAsync();
                if (names.Count != 1) throw new ConfigurationException($"Bitte den Anmeldenamen angeben. Administratoren: {(names.Count == 0 ? "keine" : string.Join(", ", names))}");
                name = names[0];
            }
            var password = generate ? GeneratePassword() : ReadPassword(name);
            try
            {
                await users.ResetFromConsoleAsync(name, password, makeAdministrator);
            }
            catch (ApiException ex) when (ex.Code == CommonErrors.NotFound.Code)
            {
                throw new ConfigurationException($"Ein Konto „{name}“ gibt es nicht. Administratoren: {string.Join(", ", await users.AdministratorNamesAsync())}");
            }
            Console.WriteLine($"Kennwort für „{name}“ gesetzt. Es muss bei der nächsten Anmeldung geändert werden; offene Sitzungen sind beendet.");
            if (generate) Console.WriteLine($"Kennwort: {password}");
            return 0;
        });
    }

    private static async Task<int> VerifyAsync(Arguments args)
    {
        var options = Options(args);
        args.CheckAllUsed();
        return await WithDatabaseAsync(options, async services =>
        {
            var result = await services.GetRequiredService<AuditChain>().VerifyAsync();
            if (result.Ok)
            {
                Console.WriteLine($"In Ordnung: {result.Checked} Einträge geprüft{(result.Checked == 0 ? "" : $" ({result.FirstNumber} bis {result.LastNumber})")}.");
                if (result.LastNumber is not null) Console.WriteLine($"Prüfsumme des letzten Eintrags: {result.LastHash}");
                return 0;
            }
            Console.Error.WriteLine($"NICHT in Ordnung: Eintrag {result.Problem!.Number} {result.Problem.Kind switch
            {
                "missing" => "fehlt",
                "truncated" => "und folgende fehlen am Ende",
                "unsealed" => "am Ende ist nicht mit dem Hauptschlüssel dieses Servers versiegelt; das Ende wurde außerhalb der Setzerei geändert, oder der Schlüssel ist ein anderer",
                _ => "oder sein Vorgänger wurde nachträglich verändert",
            }}. Geprüft: {result.Checked}.");
            return 1;
        });
    }

    private static async Task<int> BackupAsync(Arguments args)
    {
        var options = Options(args);
        var (output, includeKey) = (args.Value("output"), args.Has("include-key"));
        args.CheckAllUsed();
        if (options.Database.Kind != DatabaseKind.Sqlite)
        {
            throw new ConfigurationException("PostgreSQL sichert die Setzerei nicht selbst. Mit den Werkzeugen von PostgreSQL:\n"
                + "  pg_dump --format=custom --file=setzerei.dump <Datenbank>\n"
                + $"Dazu den Hauptschlüssel sichern: {Path.Combine(options.DataFolder, MasterKey.FileName)}\nAusführlich: docs/backup.md");
        }
        return await WithDatabaseAsync(options, async services =>
        {
            var path = await services.GetRequiredService<BackupService>().CreateAsync(Actor.System("Konsole"), output, includeKey);
            Console.WriteLine($"Gesichert: {path} ({new FileInfo(path).Length / 1024.0 / 1024.0:0.0} MiB)");
            Console.WriteLine(includeKey
                ? "Die Sicherung enthält den Hauptschlüssel und damit alle gespeicherten Geheimnisse. Entsprechend verwahren."
                : $"Nicht enthalten ist der Hauptschlüssel. Ohne ihn sind gespeicherte Geheimnisse verloren; einmal getrennt sichern: {Path.Combine(options.DataFolder, MasterKey.FileName)}");
            return 0;
        });
    }

    private static async Task<int> RestoreAsync(Arguments args, string file)
    {
        var options = Options(args);
        args.CheckAllUsed();
        if (options.Database.Kind != DatabaseKind.Sqlite)
        {
            throw new ConfigurationException("PostgreSQL mit seinen eigenen Werkzeugen zurückspielen (alle Setzerei-Server vorher beenden):\n"
                + "  pg_restore --clean --if-exists --no-owner --single-transaction --dbname=<Datenbank> setzerei.dump\n"
                + "Danach und vor dem ersten Start: setzerei restore --after-pg-restore\nAusführlich: docs/backup.md");
        }
        var folder = new DataFolder(options.DataFolder);
        using var gate = FolderLock.TryTake(folder) ?? throw new ConfigurationException("Der Server läuft noch. Bitte zuerst beenden.");
        var result = await BackupService.RestoreAsync(Path.GetFullPath(file), folder, ServerHost.Modules, options, new Clock(TimeProvider.System));
        await using (var services = ServerHost.BuildServices(options))
        {
            await services.GetRequiredService<Migrator>().RunAsync();
            await services.GetRequiredService<RestoreCleanupService>().RunPendingAsync(Actor.System("Konsole"));
        }
        Console.WriteLine($"Zurückgespielt: Stand vom {result.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} (Version {result.Version}). Der Server kann wieder starten.");
        foreach (var note in result.Notes) Console.WriteLine(note);
        return 0;
    }

    /// <summary>
    /// PostgreSQL wird mit seinen eigenen Werkzeugen zurückgespielt. Was der alte Stand noch vorhatte, darf danach nicht von selbst weiterlaufen.
    /// </summary>
    private static async Task<int> AfterPgRestoreAsync(Arguments args)
    {
        var options = Options(args);
        args.CheckAllUsed();
        if (options.Database.Kind != DatabaseKind.PostgreSql) throw new ConfigurationException("Diesen Schritt gibt es nur mit PostgreSQL. SQLite: setzerei restore <datei>");
        await using var services = ServerHost.BuildServices(options);
        var db = services.GetRequiredService<Db>();
        try
        {
            if (!await db.ReadAsync(r => r.Dialect.TableExistsAsync(r, "schema_migrations"))) throw new ConfigurationException("In dieser Datenbank gibt es keine Tabellen der Setzerei. Zuerst pg_restore ausführen.");
            await services.GetRequiredService<Migrator>().RunAsync();
            await services.GetRequiredService<RestoreCleanupService>().RunAfterForeignRestoreAsync(Actor.System("Konsole"));
        }
        catch (Exception ex) when (db.IsUnavailable(ex))
        {
            throw new ConfigurationException($"Die Datenbank ist nicht erreichbar: {ex.Message}");
        }
        Console.WriteLine("Aufgeräumt: Sitzungen beendet, Alleinrechte gelöst, offene Arbeiten des alten Standes angehalten. Die Server können wieder starten.");
        return 0;
    }

    private static int CreateCertificate(Arguments args)
    {
        var options = Options(args);
        var names = args.Values("name");
        var days = args.Number("days", 1, 3650) ?? 825;
        args.CheckAllUsed();
        if (names.Count == 0) names = [.. new[] { Dns.GetHostName(), "localhost", "127.0.0.1", "::1" }.Distinct(StringComparer.OrdinalIgnoreCase)];
        foreach (var name in names)
        {
            if (Uri.CheckHostName(name) == UriHostNameType.Unknown) throw new ConfigurationException($"„{name}“ ist weder Rechnername noch IP-Adresse.");
        }
        var folder = new DataFolder(options.DataFolder);
        var path = folder.Path(CertificateHolder.DefaultFile);
        if (File.Exists(path)) throw new ConfigurationException($"Es gibt schon ein Zertifikat: {path}. Zum Ersetzen vorher löschen.");
        DataFolder.WritePrivateFile(path, CertificateHolder.CreateSelfSigned(names, DateTimeOffset.UtcNow, days));
        Console.WriteLine($"""
            Zertifikat angelegt: {path}
            Gilt {days} Tage für: {string.Join(", ", names)}
            Der Server benutzt es, sobald eine https-Adresse eingetragen ist, z. B. in {Configuration.FileName}: "urls": ["https://*:9443"]
            Browser warnen, bis das Zertifikat auf den Rechnern als vertrauenswürdig eingetragen ist. Für den Betrieb besser eines der eigenen Zertifizierungsstelle verwenden.
            """);
        return 0;
    }

    /// <summary>
    /// Öffnet eine vorhandene Datenbank. Läuft kein Server, wird sie vorher auf den Stand dieses Programms gebracht; läuft einer, hat er
    /// das schon getan. Die Alleinnutzung des Ordners gilt nur für diese Vorbereitung: Der Server soll starten können, auch während eine
    /// lange Sicherung oder Prüfung läuft.
    /// </summary>
    private static async Task<int> WithDatabaseAsync(SetzereiOptions options, Func<IServiceProvider, Task<int>> work)
    {
        if (options.Database.Kind == DatabaseKind.Sqlite && !File.Exists(Path.Combine(options.DataFolder, DatabaseOptions.SqliteFileName)))
        {
            throw new ConfigurationException($"In diesem Ordner gibt es keine Datenbank der Setzerei: {options.DataFolder}. Anderer Ordner mit --data.");
        }
        await using var services = ServerHost.BuildServices(options);
        var db = services.GetRequiredService<Db>();
        try
        {
            if (options.Database.Kind == DatabaseKind.Sqlite)
            {
                using var gate = FolderLock.TryTake(services.GetRequiredService<DataFolder>());
                if (gate is not null) await services.GetRequiredService<Migrator>().RunAsync(() => services.GetRequiredService<BackupService>().BeforeUpgradeAsync());
            }
            return await work(services);
        }
        catch (Exception ex) when (db.IsUnavailable(ex))
        {
            throw new ConfigurationException($"Die Datenbank ist nicht erreichbar: {ex.Message}");
        }
    }

    private static string ReadPassword(string name)
    {
        if (Console.IsInputRedirected) return Console.In.ReadLine() ?? "";
        var password = ReadHidden($"Neues Kennwort für „{name}“: ");
        return ReadHidden("Noch einmal: ") == password ? password : throw new ConfigurationException("Die Eingaben stimmen nicht überein.");
    }

    private static string ReadHidden(string prompt)
    {
        Console.Write(prompt);
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace && text.Length > 0) text.Length--;
            else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }
        Console.WriteLine();
        return text.ToString();
    }

    /// <summary>Kennwort, das jede einstellbare Regel erfüllt und sich ohne Verwechslungen abtippen lässt.</summary>
    internal static string GeneratePassword()
    {
        const string letters = "abcdefghijkmnpqrstuvwxyz";
        const string capitals = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string digits = "23456789";
        while (true)
        {
            var password = string.Join('-', Enumerable.Range(0, 6).Select(_ => RandomNumberGenerator.GetString(letters + capitals + digits, 4)));
            if (password.Any(char.IsAsciiLetterLower) && password.Any(char.IsAsciiLetterUpper) && password.Any(char.IsAsciiDigit)) return password;
        }
    }

    private static void DeleteQuietly(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Der Ordner der Demo ließ sich nicht löschen: {folder}");
        }
    }
}
