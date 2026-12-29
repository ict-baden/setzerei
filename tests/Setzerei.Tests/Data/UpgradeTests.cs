// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Setzerei.Core;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Exchange;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Hosting;
using Setzerei.Tests.Clients;
using Setzerei.Tests.Exchange;
using Setzerei.Tests.Library;

namespace Setzerei.Tests.Data;

/// <summary>
/// Eine Datenbank aus der Zeit vor Umgebungen, Netzlaufwerk und Computern startet mit dem heutigen Programm und verliert dabei nichts.
/// <c>stand-1.db.gz</c> hat das damalige Programm mit seinen Beispieldaten geschrieben (gekürzt auf wenige Aufträge); die Datei bleibt, wie sie ist.
/// </summary>
public sealed class UpgradeTests
{
    /// <summary>Schlüssel, mit dem der alte Server seine Geheimnisse verschlüsselt hat. Er schützt nur Beispieldaten.</summary>
    private static readonly string Key = Convert.ToBase64String([.. Enumerable.Range(1, 32).Select(i => (byte)i)]);

    /// <summary>Was ein Start weder ergänzt noch fortschreibt.</summary>
    private static readonly string[] Fixed = ["security_users", "security_roles", "library_folders", "library_files", "library_revisions", "approval_workflows", "printers", "webapps_apps", "automation_automations", "variables_connections", "settings"];

    [DbTheory]
    public async Task An_earlier_database_is_brought_up_to_date_without_losing_anything(DatabaseKind kind)
    {
        // Eine Stunde nach dem alten Stand: Später wären Freigaben daraus fällig und Schlüssel abgelaufen, und der Server räumte sie zu Recht ab.
        var time = new ShiftedTime(new DateTimeOffset(2026, 12, 24, 6, 0, 0, TimeSpan.Zero));
        var before = new Dictionary<string, long>();
        await using var pair = await ServerPair.StartAsync(kind, await SetzereiFixture.StartEmptyAsync(kind, options =>
        {
            options = options with { MasterKey = Key };
            before = FillAsync(options).GetAwaiter().GetResult();
            return options;
        }, time: time), time: time);
        var server = pair.Source;

        // Alles ist noch da, und jede Migration ist genau einmal gelaufen.
        foreach (var (table, count) in before.Where(b => b.Key is not ("nodes" or "leases")))
        {
            var now = await CountAsync(server, table);
            Assert.True(Fixed.Contains(table) ? now == count : now >= count, $"{table}: {count} vorher, {now} nachher");
        }
        Assert.All(Fixed, t => Assert.True(before.GetValueOrDefault(t) > 0, t));
        Assert.Equal(server.Get<ModuleCatalog>().Migrations.Count, await CountAsync(server, "schema_migrations"));
        Assert.Equal(["clients", "computers", "exchange"], await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT module FROM schema_migrations WHERE number = 1 AND applied_at > (SELECT MIN(applied_at) FROM schema_migrations) + 60000 ORDER BY module")));
        Assert.Equal(kind == DatabaseKind.Sqlite ? 1 : 0, Directory.Exists(Path.Combine(server.Options.DataFolder, "backup")) ? Directory.GetFiles(Path.Combine(server.Options.DataFolder, "backup"), "vor-aktualisierung-*.zip").Length : 0);
        Assert.True((await server.Get<AuditChain>().VerifyAsync()).Ok);
        var secrets = new List<string>();
        foreach (var column in server.Get<IEnumerable<SecretColumn>>()) secrets.AddRange(await server.Db.ReadAsync(r => r.QueryAsync<string>($"SELECT {column.Column} FROM {column.Table} WHERE {column.Column} IS NOT NULL")));
        Assert.NotEmpty(secrets);
        Assert.All(secrets, s => Assert.True(server.Get<ISecretProtector>().IsCurrent(s)));

        // Anmelden, lesen, drucken wie zuvor.
        var admin = await server.SignInAsync(DemoAccounts.Administrator, DemoAccounts.Password);
        foreach (var path in new[] { "/library/folders", "/printers?limit=10", "/print/jobs?limit=10", "/history/jobs?limit=10", "/webapps?limit=10", "/automations?limit=10", "/reports/printers", "/notices", "/computers?limit=10", "/sites", "/sync/sources", "/sync/partners?limit=5", "/imports?limit=5", "/me/drive", "/me/watches" }) Assert.Equal((path, HttpStatusCode.OK), (path, (await admin.GetAsync(path)).Status));
        foreach (var id in await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM library_files WHERE trash_id IS NULL"))) Assert.NotEmpty((await server.Files().ContentAsync(server.System, id, null)).Bytes);
        var printer = await server.Db.ReadAsync(r => r.FirstAsync<string>("SELECT id FROM printers WHERE computer_id IS NULL AND enabled = 1 ORDER BY name LIMIT 1"));
        Assert.NotNull(printer);
        await server.Get<IPrintService>().SubmitRawAsync(server.System, new RawPrintRequest { Printer = printer, Data = "^XA^XZ"u8.ToArray(), JobName = "Danach", Source = PrintSource.Api });

        // Neues arbeitet mit Altem: Netzlaufwerk für ein altes Konto, Änderungen seit einer Position, Aufräumen, Abgleich.
        var account = (await server.Get<IAccessFactory>().ForUserAsync((await server.Db.ReadAsync(r => r.FirstAsync<string>("SELECT id FROM security_users WHERE user_name = @name", new { name = DemoAccounts.Administrator })))!))!;
        var drive = await Drive.OfAsync(server, DemoAccounts.Administrator, account);
        Assert.NotEmpty(await drive.NamesAsync("/"));
        await drive.PutAsync("/Nach der Aktualisierung.plakette", Samples.Template()).Ok(HttpStatusCode.Created);
        await admin.PostAsync("/computers", new { name = "Packplatz" }).Ok(HttpStatusCode.Created);
        await server.Get<DraftCleanup>().PreviewAsync(server.System, new DraftRule { Keep = 1, Days = 1 });
        var source = await pair.AddSourceAsync();
        var run = await pair.SyncAsync(source);
        Assert.True(run.Done > 5);
        Assert.Equal(0, run.Failed);
        Assert.Equal(0, (await pair.PreviewAsync(source)).Total);
    }

    private static Task<long> CountAsync(SetzereiFixture server, string table) => server.Db.ReadAsync(r => r.ScalarAsync<long>($"SELECT COUNT(*) FROM {table}"));

    /// <summary>Legt den alten Stand an, bevor der Server zum ersten Mal startet. Liefert die Zeilen je Tabelle.</summary>
    private static async Task<Dictionary<string, long>> FillAsync(SetzereiOptions options)
    {
        // Für PostgreSQL liegt die alte Datei außerhalb: Einen Datenordner mit fremden Dateien, den andere lesen können, lehnt der Server unter Linux zu Recht ab.
        using var aside = new TempFolder();
        var file = aside.File("alt.db");
        if (options.Database.Kind == DatabaseKind.Sqlite)
        {
            Directory.CreateDirectory(options.DataFolder);
            file = Path.Combine(options.DataFolder, DatabaseOptions.SqliteFileName);
        }
        await using (var packed = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Data", "stand-1.db.gz")), CompressionMode.Decompress))
        await using (var target = File.Create(file)) await packed.CopyToAsync(target);
        await using var old = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await old.OpenAsync();
        var tables = await ListAsync(old, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY rowid");
        var counts = new Dictionary<string, long>();
        foreach (var table in tables) counts[table] = long.Parse((await ListAsync(old, $"SELECT COUNT(*) FROM {table}"))[0], System.Globalization.CultureInfo.InvariantCulture);
        if (options.Database.Kind == DatabaseKind.Sqlite) return counts;

        // PostgreSQL: dieselben alten Migrationen, dann dieselben Zeilen. Dass die Migrationen noch die alten sind, prüft der Start an ihren Prüfsummen.
        var known = ServerHost.Modules.Migrations.ToDictionary(m => $"{m.Module} {m.Number}");
        await using var db = new Db(new PostgresDialect(options.Database.ConnectionString!), NullLogger<Db>.Instance);
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync((await ListAsync(old, "SELECT sql FROM sqlite_master WHERE name = 'schema_migrations'"))[0]);
            foreach (var migration in await ListAsync(old, "SELECT module || ' ' || number FROM schema_migrations ORDER BY rowid")) await tx.ExecuteAsync(known[migration].Sql);
            foreach (var table in tables)
            {
                await using var command = old.CreateCommand();
                command.CommandText = $"SELECT * FROM {table}";
                await using var reader = await command.ExecuteReaderAsync();
                var rows = new List<Dictionary<string, object?>>();
                while (await reader.ReadAsync()) rows.Add(Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName, i => reader.IsDBNull(i) ? null : reader.GetValue(i) is byte[] bytes ? "\\x" + Convert.ToHexString(bytes) : reader.GetValue(i)));
                await tx.ExecuteAsync($"DELETE FROM {table}"); // was eine Migration selbst einträgt, steht auch im alten Stand
                await tx.ExecuteAsync($"INSERT INTO {table} SELECT * FROM jsonb_populate_recordset(CAST(NULL AS {table}), CAST(@rows AS jsonb))", new { rows = System.Text.Json.JsonSerializer.Serialize(rows) });
            }
        });
        return counts;
    }

    private static async Task<IReadOnlyList<string>> ListAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<string>();
        while (await reader.ReadAsync()) result.Add(Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        return result;
    }
}
