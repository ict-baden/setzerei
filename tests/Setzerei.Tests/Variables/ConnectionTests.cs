// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Plakette.Core.Data;
using Plakette.Core.Data.Databases;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;
using SourceKind = Plakette.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Variables;

/// <summary>Datenverbindungen: Pflege, Zugangsdaten, Probe, Ansicht, Übergabe an Plakette.</summary>
public sealed class ConnectionTests
{
    private const string Secret = "Streng-Geheim-93";

    [DbTheory]
    public async Task A_database_of_the_library_is_read_and_handed_to_plakette(DatabaseKind kind)
    {
        var library = new FakeLibrary();
        var file = library.Add("Stammdaten/Artikel.db", Articles());
        await using var server = await StartAsync(kind, library);
        var admin = await server.SignInAsync();
        var created = await admin.PostAsync("/connections", new { name = "Artikel", kind = "sqlite", targets = new[] { new { file = "stammdaten/artikel.db" } } }).Ok(HttpStatusCode.Created);
        var id = (string)created["id"]!;
        Assert.Equal(file.Id, (string)created["targets"]![0]!["fileId"]!);

        var test = await admin.PostAsync("/connections/test", new { id }).Ok();
        Assert.True((bool)test["ok"]!, test.Text);
        Assert.Equal(1, (int)test["tables"]!);
        Assert.True((bool)(await admin.GetAsync($"/connections/{id}").Ok())["lastCheck"]!["ok"]!);
        Assert.Equal("artikel", (string)(await admin.GetAsync($"/connections/{id}/tables").Ok())["items"]![0]!["name"]!);
        Assert.Equal(["nummer", "name", "preis"], (await admin.GetAsync($"/connections/{id}/columns?table=artikel").Ok())["items"]!.AsArray().Select(c => (string)c!["name"]!));
        var sample = await admin.GetAsync($"/connections/{id}/sample?table=artikel&limit=2").Ok();
        Assert.Equal(2, sample["rows"]!.AsArray().Count);
        Assert.True((bool)sample["truncated"]!);
        Assert.Equal("Schraube", (string)sample["rows"]![0]![1]!);
        await admin.GetAsync($"/connections/{id}/sample?table=gibtesnicht").Fails(VariablesErrors.ConnectionFailed);
        await admin.GetAsync($"/connections/{id}/sample?table=artikel&limit=1000").Fails(CommonErrors.BadRequest);

        var connections = server.Get<IDataConnections>();
        Assert.Equal(id, (await connections.FindAsync(["ARTIKEL", "fehlt"])).Single().Value.Id);
        string temp;
        using (var scope = await connections.OpenAsync([id], 1000))
        {
            var document = Document(new DatabaseSource { Name = "Artikel", SavedSource = new DataSourceReference { Id = id, Name = "Artikel" }, Tables = [new DatabaseTable { Name = "artikel" }] });
            scope.Check(document);
            Assert.Equal(3, Load(document, scope).Records!.Rows.Count);
            temp = scope.Context.LabelFolder!;
            Assert.True(Directory.Exists(temp));
        }
        Assert.False(Directory.Exists(temp));

        library.Remove("Stammdaten/Artikel.db");
        await admin.GetAsync($"/connections/{id}/tables").Fails(VariablesErrors.DataFileMissing);
        var missing = await admin.PostAsync("/connections/test", new { id }).Ok();
        Assert.False((bool)missing["ok"]!);
        Assert.Equal("SET-6025", (string)missing["error"]!["code"]!);
        Assert.False((bool)(await admin.GetAsync("/connections").Ok())["items"]![0]!["lastCheck"]!["ok"]!);
    }

    [Fact]
    public async Task A_label_reaches_nothing_but_the_connections_of_the_server()
    {
        var library = new FakeLibrary();
        library.Add("Artikel.db", Articles());
        await using var server = await StartAsync(DatabaseKind.Sqlite, library);
        using var folder = new TempFolder();
        var outside = Path.Combine(folder.Path, "fremd.csv");
        await File.WriteAllTextAsync(outside, "a;b\n1;2\n");
        var service = server.Get<ConnectionService>();
        var item = await service.CreateAsync(server.System, Input("Artikel", SourceKind.Sqlite, new ConnectionTargetInput { File = "Artikel.db" }));
        var reference = new DataSourceReference { Id = item.Id, Name = item.Name };

        using (var scope = await service.OpenAsync([item.Id], 100))
        {
            // Datei des Servers, die in der Vorlage selbst steht
            Refused(new DatabaseSource { Name = "x", Kind = SourceKind.Csv, Connection = new DatabaseConnection { FilePath = outside } });
            // fremder Server
            Refused(new DatabaseSource { Name = "x", Kind = SourceKind.PostgreSql, Connection = new DatabaseConnection { Server = "127.0.0.1", Database = "x" } });
            // Verweis auf eine Verbindung, die es hier nicht gibt, mit eingebetteter Kopie
            Refused(new DatabaseSource { Name = "x", Kind = SourceKind.Csv, SavedSource = new DataSourceReference { Id = "fremd", Name = "Fremd" }, Connection = new DatabaseConnection { FilePath = outside } });

            void Refused(DatabaseSource source) => Assert.Equal(VariablesErrors.SourceNotAllowed.Code, Assert.Throws<ApiException>(() => scope.Check(Document(source))).Code);
        }

        var query = new DatabaseSource { Name = "Artikel", SavedSource = reference, Query = "SELECT name FROM artikel WHERE nummer = 'A-2'" };
        using (var scope = await service.OpenAsync([item.Id], 100))
        {
            Assert.Equal(VariablesErrors.QueryNotAllowed.Code, Assert.Throws<ApiException>(() => scope.Check(Document(query))).Code);
            // Auch wer die Prüfung vergisst, führt keine fremde Abfrage aus.
            Assert.Equal(DatabaseErrorKind.QueryNotConfirmed, Load(Document(query), scope).ErrorKind);
        }
        await service.UpdateAsync(server.System, item.Id, new ConnectionInput { AllowQueries = true }, item.Version);
        using (var scope = await service.OpenAsync([item.Id], 100))
        {
            scope.Check(Document(query));
            Assert.Equal("Mutter", Load(Document(query), scope).Records!.Rows.Single()[0]);
            var writing = new DatabaseSource { Name = "Artikel", SavedSource = reference, Query = "DELETE FROM artikel" };
            scope.Check(Document(writing));
            Assert.NotNull(Load(Document(writing), scope).ErrorKind);
            Assert.Equal(3, Load(Document(new DatabaseSource { Name = "Artikel", SavedSource = reference, Tables = [new DatabaseTable { Name = "artikel" }] }), scope).Records!.Rows.Count);
        }
        await service.UpdateAsync(server.System, item.Id, new ConnectionInput { Enabled = false }, item.Version + 1);
        Assert.Empty(await service.FindAsync([item.Id]));
        await service.OpenAsync([item.Id], 100).Throws(VariablesErrors.ConnectionUnknown);
    }

    [DbTheory]
    public async Task Passwords_are_encrypted_and_never_leave_the_server(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind, new FakeLibrary());
        var admin = await server.SignInAsync();
        var target = new { server = "127.0.0.1", port = 1, database = "lager", authentication = "password", userName = "leser", password = Secret };
        var created = await admin.PostAsync("/connections", new { name = "Lager", kind = "postgreSql", targets = new[] { target } }).Ok(HttpStatusCode.Created);
        var id = (string)created["id"]!;
        Assert.DoesNotContain(Secret, created.Text);
        Assert.True((bool)created["targets"]![0]!["hasPassword"]!);
        var stored = await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT password FROM variables_connection_targets"));
        Assert.DoesNotContain(Secret, stored);
        Assert.Equal(Secret, server.Get<ISecretProtector>().Unprotect("variables.connection", stored!));

        // Ohne neues Kennwort bleibt das alte – aber nicht für ein anderes Ziel.
        await admin.PatchAsync($"/connections/{id}", new { version = 1, targets = new[] { new { target.server, target.port, database = "lager2", target.authentication, target.userName } } }).Ok();
        Assert.Equal(["variables.passwordAgain"], (await admin.PatchAsync($"/connections/{id}", new { version = 2, targets = new[] { new { server = "192.0.2.7", target.port, target.database, target.authentication, target.userName } } })
            .Fails(CommonErrors.Invalid)).FieldErrors("targets[0].password"));
        Assert.Equal(["variables.passwordAgain"], (await admin.PostAsync("/connections/test", new { id, connection = new { targets = new[] { new { server = "192.0.2.7", target.port, target.database, target.authentication, target.userName } } } })
            .Fails(CommonErrors.Invalid)).FieldErrors("targets[0].password"));
        Assert.Contains("variables.parameterSecret", (await admin.PatchAsync($"/connections/{id}", new { version = 2, targets = new[] { new { target.server, target.port, target.database, target.authentication, target.userName, parameters = new { Password = "x" } } } })
            .Fails(CommonErrors.Invalid)).Text);

        var failed = await admin.PostAsync("/connections/test", new { id }).Ok();
        Assert.False((bool)failed["ok"]!);
        Assert.Equal("SET-6022", (string)failed["error"]!["code"]!);
        Assert.DoesNotContain(Secret, failed.Text);
        Assert.DoesNotContain(Secret, string.Join('\n', await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT COALESCE(changes, '') || COALESCE(details, '') FROM audit_log"))));

        // Wer keine Verbindungen verwalten darf, sieht nur, dass es sie gibt.
        var reader = await server.SignInWithAsync(Permissions.VariablesView);
        var seen = await reader.GetAsync($"/connections/{id}").Ok();
        Assert.DoesNotContain("127.0.0.1", seen.Text);
        Assert.DoesNotContain("leser", seen.Text);
        await reader.GetAsync($"/connections/{id}/tables").Fails(CommonErrors.Forbidden);
        await reader.PostAsync("/connections/test", new { id }).Fails(CommonErrors.Forbidden);
    }

    /// <summary>Ersetzungen pflegen andere Personen als Verbindungen: Wer sie ändert, lenkt damit kein gespeichertes Kennwort um.</summary>
    [DbTheory]
    public async Task Replacements_cannot_redirect_a_stored_password(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind, new FakeLibrary());
        var admin = await server.SignInAsync();
        var target = new { server = "%erp%", port = 1, database = "lager", authentication = "password", userName = "%konto%", password = "%geheim%" };
        async Task<int> Table(int version, string erp, string account = "leser", string secret = Secret) => (int)(await (version == 0
            ? admin.PostAsync("/replacements", new { name = "ERP", purpose = "connections", match = "part", entries = Entries(erp, account, secret) })
            : admin.PatchAsync($"/replacements/{(string)(await admin.GetAsync("/replacements"))["items"]![0]!["id"]!}", new { version, entries = Entries(erp, account, secret) })).Ok())["version"]!;
        var version = await Table(0, "127.0.0.1");
        var created = await admin.PostAsync("/connections", new { name = "Lager", kind = "postgreSql", targets = new[] { target } }).Ok();
        var id = (string)created["id"]!;
        async Task<string> Test() => (string)(await admin.PostAsync("/connections/test", new { id }).Ok())["error"]!["code"]!;
        Assert.Equal("SET-6022", await Test()); // verbindet, nur antwortet dort niemand

        // Neues Kennwort in der Tabelle: gilt sofort. Neuer Server oder neues Konto: erst nach Eingabe des Kennworts.
        version = await Table(version, "127.0.0.1", secret: "anders");
        Assert.Equal("SET-6022", await Test());
        version = await Table(version, "127.0.0.2");
        Assert.Equal("SET-6026", await Test());
        await server.Get<ConnectionService>().OpenAsync([id], 10).Throws(VariablesErrors.TargetMoved);
        var unchanged = new { target.server, target.port, target.database, target.authentication, target.userName };
        Assert.Equal(["variables.passwordAgain"], (await admin.PatchAsync($"/connections/{id}", new { version = 1, targets = new[] { unchanged } })).FieldErrors("targets[0].password"));
        await admin.PatchAsync($"/connections/{id}", new { version = 1, targets = new[] { target } }).Ok();
        Assert.Equal("SET-6022", await Test());
        version = await Table(version, "127.0.0.2", account: "verwalter");
        Assert.Equal("SET-6026", await Test());
        await Table(version, "127.0.0.2");
        Assert.Equal("SET-6022", await Test());

        static object[] Entries(string erp, string account, string secret) =>
            [new { label = "Server", search = "%erp%", replacement = erp }, new { label = "Konto", search = "%konto%", replacement = account }, new { label = "Kennwort", search = "%geheim%", replacement = secret }];
    }

    [Fact]
    public async Task Each_environment_has_its_own_target()
    {
        var library = new FakeLibrary();
        library.Add("test.csv", Encoding.UTF8.GetBytes("ort\nTestlager\n"));
        library.Add("echt.csv", Encoding.UTF8.GetBytes("ort\nHauptlager\n"));
        await using var server = await StartAsync(DatabaseKind.Sqlite, library);
        var service = server.Get<ConnectionService>();
        var item = await service.CreateAsync(server.System, Input("Orte", SourceKind.Csv, new ConnectionTargetInput { File = "echt.csv", Environment = TargetEnvironment.Production },
            new ConnectionTargetInput { File = "test.csv", Environment = TargetEnvironment.Test }));

        await SetEnvironmentAsync(EnvironmentKind.Production);
        Assert.Equal("Hauptlager", (await service.SampleAsync(server.System, item.Id, null, 10)).Rows[0][0]);
        await SetEnvironmentAsync(EnvironmentKind.Test);
        Assert.Equal("Testlager", (await service.SampleAsync(server.System, item.Id, null, 10)).Rows[0][0]);
        Assert.Equal(TargetEnvironment.Test, (await service.GetAsync(server.System, item.Id)).ActiveEnvironment);
        // Kein Ziel ist besser als das falsche: In der Entwicklung wird nicht auf Produktion ausgewichen.
        await SetEnvironmentAsync(EnvironmentKind.Development);
        Assert.Null((await service.GetAsync(server.System, item.Id)).ActiveEnvironment);
        await service.OpenAsync([item.Id], 10).Throws(VariablesErrors.ConnectionNoTarget);
        Assert.True((await service.TestAsync(server.System, new ConnectionTestRequest { Id = item.Id, Environment = TargetEnvironment.Production })).Ok);

        var twice = await Assert.ThrowsAsync<ApiException>(() => service.UpdateAsync(server.System, item.Id,
            new ConnectionInput { Targets = Targets(new ConnectionTargetInput { File = "echt.csv" }, new ConnectionTargetInput { File = "test.csv" }) }, item.Version));
        Assert.Equal("variables.duplicateEnvironment", twice.Fields!["targets[1].environment"][0].Key);

        Task SetEnvironmentAsync(EnvironmentKind kind) => server.Db.WriteAsync(tx => server.Get<ISettings>().UpdateAsync<GeneralSettings>(tx, server.System.Actor, s => s with { EnvironmentKind = kind }));
    }

    [Fact]
    public async Task Text_files_follow_their_layout()
    {
        var library = new FakeLibrary();
        library.Add("tab.txt", Encoding.Latin1.GetBytes("Kopf\nNr\tOrt\n1\tKöln\n2\tUlm\n"));
        await using var server = await StartAsync(DatabaseKind.Sqlite, library);
        var admin = await server.SignInAsync();
        var created = await admin.PostAsync("/connections", new { name = "Tab", kind = "csv", textFile = new { delimiter = "\\t", startRow = 2 }, targets = new[] { new { file = "tab.txt" } } }).Ok();
        var sample = await admin.GetAsync($"/connections/{(string)created["id"]!}/sample").Ok();
        Assert.Equal(["Nr", "Ort"], sample["columns"]!.AsArray().Select(c => (string)c!["name"]!));
        Assert.Equal("Köln", (string)sample["rows"]![0]![1]!);
        Assert.Equal(["variables.fileKindWrong"], (await admin.PostAsync("/connections", new { name = "Falsch", kind = "excel", targets = new[] { new { file = "tab.txt" } } }).Fails(CommonErrors.Invalid)).FieldErrors("targets[0].file"));
        Assert.Equal(["common.unknownReference"], (await admin.PostAsync("/connections", new { name = "Falsch", kind = "csv", targets = new[] { new { file = "C:/Windows/win.ini" } } }).Fails(CommonErrors.Invalid)).FieldErrors("targets[0].file"));
        Assert.Equal(["common.required"], (await admin.PostAsync("/connections", new { name = "Leer", kind = "csv" }).Fails(CommonErrors.Invalid)).FieldErrors("targets"));
    }

    [Fact]
    public async Task Workbooks_offer_their_sheets_as_tables()
    {
        var library = new FakeLibrary();
        library.Add("Daten/Artikel.xlsx", Workbook());
        await using var server = await StartAsync(DatabaseKind.Sqlite, library);
        var admin = await server.SignInAsync();
        var created = await admin.PostAsync("/connections", new { name = "Mappe", kind = "excel", targets = new[] { new { file = "Daten/Artikel.xlsx" } } }).Ok();
        var id = (string)created["id"]!;
        var table = (string)(await admin.GetAsync($"/connections/{id}/tables").Ok())["items"]![0]!["name"]!;
        Assert.Contains("Lager", table);
        var sample = await admin.GetAsync($"/connections/{id}/sample?table={Uri.EscapeDataString(table)}").Ok();
        Assert.Equal(["Nummer", "Name"], sample["columns"]!.AsArray().Select(c => (string)c!["name"]!));
        Assert.Equal(["4711", "Schraube"], sample["rows"]![0]!.AsArray().Select(v => (string)v!));
    }

    [Fact]
    public async Task Only_readable_files_may_be_connected()
    {
        var library = new FakeLibrary();
        library.Add("Geheim/lohn.csv", "a\n1\n"u8.ToArray(), "gesperrt");
        await using var server = await StartAsync(DatabaseKind.Sqlite, library);
        var client = await server.SignInWithAsync(Permissions.VariablesView, Permissions.VariablesConnections);
        Assert.Equal(["common.unknownReference"], (await client.PostAsync("/connections", new { name = "Lohn", kind = "csv", targets = new[] { new { file = "Geheim/lohn.csv" } } }).Fails(CommonErrors.Invalid)).FieldErrors("targets[0].file"));
    }

    [Fact]
    public async Task Replacements_fill_in_what_the_connection_leaves_open()
    {
        if (TestDatabases.Postgres is null) return;
        var real = new NpgsqlConnectionStringBuilder(TestDatabases.Postgres);
        await using var server = await StartAsync(DatabaseKind.Sqlite, new FakeLibrary());
        var admin = await server.SignInAsync();
        await admin.PostAsync("/replacements", new { name = "Zugang", purpose = "connections", match = "part", entries = new[] { new { label = "Rechner", search = "$ERP", replacement = "127.0.0.1" }, new { label = "Kennwort", search = "$PW", replacement = real.Password ?? "-" } } }).Ok();
        var created = await admin.PostAsync("/connections", new
        {
            name = "Echt", kind = "postgreSql", targets = new[] { new { server = "$ERP", port = real.Port, database = real.Database, authentication = string.IsNullOrEmpty(real.Password) ? "none" : "password", userName = real.Username, password = "$PW" } },
        }).Ok();
        var test = await admin.PostAsync("/connections/test", new { id = (string)created["id"]! }).Ok();
        Assert.True((bool)test["ok"]!, test.Text);

        // Fehlermeldungen des Treibers nennen den Ersatztext nicht.
        var wrong = await admin.PostAsync("/connections/test", new { connection = new { kind = "postgreSql", targets = new[] { new { server = "$ERP", port = 1, database = "x", authentication = "none", userName = "x" } } } }).Ok();
        Assert.False((bool)wrong["ok"]!);
        Assert.DoesNotContain("127.0.0.1", wrong.Text);
    }

    [Fact]
    public async Task Usage_names_only_visible_templates()
    {
        var library = new FakeLibrary();
        library.Add("a.csv", "a\n1\n"u8.ToArray());
        library.Usage.Add(("connection", "Orte", library.Add("Versand/Paket.plakette", [])));
        library.Usage.Add(("connection", "Orte", library.Add("Geheim/Lohn.plakette", [], "gesperrt")));
        await using var server = await StartAsync(DatabaseKind.Sqlite, library);
        var item = await server.Get<ConnectionService>().CreateAsync(server.System, Input("Orte", SourceKind.Csv, new ConnectionTargetInput { File = "a.csv" }));
        var reader = await server.SignInWithAsync(Permissions.VariablesView);
        var usage = await reader.PostAsync("/connections/usage", new { ids = new[] { item.Id } }).Ok();
        Assert.Equal(2, (int)usage["total"]!);
        Assert.Empty(usage["files"]!.AsArray());
        Assert.Equal(2, (await server.Get<ConnectionService>().UsageAsync(server.System, [item.Id])).Files.Count);
    }

    [Fact]
    public async Task Every_kind_is_offered_and_understood_by_plakette()
    {
        await using var server = await StartAsync(DatabaseKind.Sqlite, new FakeLibrary());
        var admin = await server.SignInAsync();
        var kinds = (await admin.GetAsync("/connections/kinds").Ok())["items"]!.AsArray().Select(k => ((string)k!["kind"]!, (string)k["source"]!)).ToList();
        Assert.Equal(7, kinds.Count);
        foreach (var (kind, source) in kinds.Where(k => k.Item2 != "file"))
        {
            object target = source == "dsn" ? new { dsn = "Gibt es nicht" } : new { server = "127.0.0.1", port = 1, database = "x", authentication = "password", userName = "x", password = "x" };
            var answer = await admin.PostAsync("/connections/test", new { connection = new { kind, timeoutSeconds = 2, targets = new[] { target } } }).Ok();
            Assert.False((bool)answer["ok"]!);
            Assert.Equal("SET-6022", (string)answer["error"]!["code"]!);
        }
        await admin.PostAsync("/connections/test", new { connection = new { kind = "access", targets = new[] { new { file = "x.mdb" } } } }).Fails(CommonErrors.Invalid);
    }

    /// <summary>Kleinste gültige Arbeitsmappe mit einem Blatt „Lager“.</summary>
    private static byte[] Workbook()
    {
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string package = "http://schemas.openxmlformats.org/package/2006";
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Part("[Content_Types].xml", $"<Types xmlns='{package}/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/><Override PartName='/xl/worksheets/sheet1.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/></Types>");
            Part("_rels/.rels", $"<Relationships xmlns='{package}/relationships'><Relationship Id='r1' Type='{office}/officeDocument' Target='xl/workbook.xml'/></Relationships>");
            Part("xl/workbook.xml", $"<workbook xmlns='{main}' xmlns:r='{office}'><sheets><sheet name='Lager' sheetId='1' r:id='r1'/></sheets></workbook>");
            Part("xl/_rels/workbook.xml.rels", $"<Relationships xmlns='{package}/relationships'><Relationship Id='r1' Type='{office}/worksheet' Target='worksheets/sheet1.xml'/></Relationships>");
            Part("xl/worksheets/sheet1.xml", $"<worksheet xmlns='{main}'><sheetData><row r='1'>{Text("A1", "Nummer")}{Text("B1", "Name")}</row><row r='2'><c r='A2'><v>4711</v></c>{Text("B2", "Schraube")}</row></sheetData></worksheet>");

            void Part(string name, string content)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
        }
        return stream.ToArray();

        static string Text(string cell, string value) => $"<c r='{cell}' t='inlineStr'><is><t>{value}</t></is></c>";
    }

    private static Task<SetzereiFixture> StartAsync(DatabaseKind kind, FakeLibrary library) => SetzereiFixture.StartAsync(kind, services: s =>
        s.AddSingleton<ILibrary>(library).AddSingleton<ILibraryContent>(library).AddSingleton<ILibraryUsage>(library));

    private static LoadedDatabase Load(LabelDocument document, IDataConnectionScope scope) => DatabaseData.Load(document, scope.Context, new Dictionary<string, string>(), default).Databases.Values.Single();

    private static LabelDocument Document(DatabaseSource source) => new() { Labels = [new LabelDefinition { Databases = [source] }] };

    private static Optional<IReadOnlyList<ConnectionTargetInput>> Targets(params ConnectionTargetInput[] targets) => new(targets, true);

    private static ConnectionInput Input(string name, SourceKind kind, params ConnectionTargetInput[] targets) => new() { Name = new Optional<string?>(name, true), Kind = kind, Targets = Targets(targets) };

    private static byte[] Articles()
    {
        using var folder = new TempFolder();
        var path = Path.Combine(folder.Path, "a.db");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE artikel (nummer TEXT, name TEXT, preis REAL); INSERT INTO artikel VALUES ('A-1', 'Schraube', 0.12), ('A-2', 'Mutter', 0.08), ('A-3', 'Scheibe', 0.02);";
            command.ExecuteNonQuery();
        }
        return File.ReadAllBytes(path);
    }
}
