// SPDX-License-Identifier: MIT
using System.Net;
using Npgsql;
using Setzerei.Core;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Variables;

namespace Setzerei.Tests.Automation;

/// <summary>Lesen und Schreiben über Datenverbindungen auf einem echten Server; ohne PostgreSQL entfällt das.</summary>
public sealed class DataTests
{
    [Fact]
    public async Task Rows_are_read_marked_and_written_back_on_a_real_server()
    {
        if (TestDatabases.Postgres is null) return;
        var table = $"auftrag_{Guid.NewGuid():N}"[..20];
        await ExecuteAsync($"CREATE TABLE {table} (nr bigint PRIMARY KEY, artikel text, menge numeric(10,2), \"Status Druck\" smallint, gedruckt timestamp); INSERT INTO {table} VALUES (1, '4711', 2, NULL, NULL), (2, 'falsch', 1, NULL, NULL), (3, '4713', 1, 1, NULL)");
        try
        {
            await using var server = await AutomationServer.StartAsync();
            var connection = await ConnectionAsync(server, allowWrites: true);
            var data = server.Server.Get<IDataConnections>();

            // Werte, die wie Befehle oder Felder aussehen, bleiben Werte.
            Assert.Empty((await data.ReadAsync(connection, new DataQuery { Unattended = true, Table = table, Limit = 10, Where = [new DataCondition("artikel", "' OR 1=1 --{nr}")] })).Rows);
            await data.ReadAsync(connection, new DataQuery { Unattended = true, Table = table, Limit = 1, OrderBy = "fehlt" }).Throws(VariablesErrors.ColumnMissing);
            await data.WriteAsync(connection, new DataWrite { Kind = DataWriteKind.Update, Table = table, Key = new Dictionary<string, string> { ["nr"] = "1" }, Values = new Dictionary<string, string> { ["menge"] = "viele" } }).Throws(VariablesErrors.ColumnValue);

            var definition = server.Folder() with
            {
                Source = new SourceDefinition { Kind = SourceKind.Database, Database = new DatabaseTableSource { ConnectionId = connection, Table = table, Selection = RowSelection.Flag, KeyColumn = "nr", FlagColumn = "Status Druck", PollSeconds = 1 } },
                Repeats = RepeatHandling.Print,
                Reply = new ReplyDefinition { Database = new DatabaseReply { On = ReplyOn.Success, ConnectionId = connection, Table = table, KeyColumn = "nr", KeyValue = "{nr}", Values = new Dictionary<string, string> { ["gedruckt"] = "2026-05-31T10:00:00", ["artikel"] = "{artikel}'s \"{$labels}\"" } } },
            };
            var (id, _) = await server.ActivateAsync(definition);
            await server.RunsAsync(id, 2);
            await AutomationServer.UntilAsync(async () => await ScalarAsync($"SELECT string_agg(nr || ':' || \"Status Druck\" || ':' || artikel || ':' || (gedruckt IS NOT NULL), ',' ORDER BY nr) FROM {table}") == "1:1:4711's \"2\":true,2:9:falsch:false,3:1:4713:false", "alle Zeilen gekennzeichnet");
            Assert.Equal(2, server.Device.Labels);

            var (keyed, _) = await server.ActivateAsync(definition with { Source = new SourceDefinition { Kind = SourceKind.Database, Database = new DatabaseTableSource { ConnectionId = connection, Table = table, KeyColumn = "nr", PollSeconds = 1 } }, Reply = new ReplyDefinition() }, "Nach Schlüssel");
            await AutomationServer.UntilAsync(async () => await server.Server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT bookmark FROM automation_automations WHERE id = @keyed", new { keyed })) is not null, "Merker gesetzt");
            await ExecuteAsync($"INSERT INTO {table} VALUES (10, '4720', 1, 1, NULL), (9, '4719', 1, 1, NULL)");
            await server.RunsAsync(keyed, 2);
            Assert.Equal(["4711", "4719", "4720"], AutomationServer.Articles(server.Device));
        }
        finally
        {
            await ExecuteAsync($"DROP TABLE {table}");
        }
    }

    /// <summary>Jeder übliche Spaltentyp mit Werten, die als lesbarer Text ungenau würden.</summary>
    public static TheoryData<string, string, string> KeyTypes => new()
    {
        { "bigint", "9007199254740993", "2" }, { "uuid", "0f8fad5b-d9cb-469f-a165-70867728950e", "7c9e6679-7425-40de-944b-e07fc1f90ae7" }, { "numeric(20,6)", "12345678901234.567891", "2" }, { "char(12)", "A 1", "a 1" },
        { "text", " Rand {nr} ", "'; --" }, { "date", "2026-05-31", "2026-06-01" }, { "real", "0.1", "16777217" }, { "double precision", "0.30000000000000004", "1e300" }, { "timestamp", "2026-05-31 10:00:00.123456", "2026-05-31 10:00:07" },
        { "timestamptz", "2026-05-31 10:00:00.123456+02", "2026-10-25 02:30:00+01" }, { "time", "10:00:00.5", "10:00:00.000001" }, { "bytea", "\\x00ff10", "\\x00ff11" },
    };

    [Theory, MemberData(nameof(KeyTypes))]
    public async Task A_row_is_found_again_by_every_kind_of_key(string type, string first, string second)
    {
        if (TestDatabases.Postgres is null) return;
        var table = $"schluessel_{Guid.NewGuid():N}"[..20];
        await ExecuteAsync($"CREATE TABLE {table} (nr {type} PRIMARY KEY, artikel text); INSERT INTO {table} VALUES ('{first.Replace("'", "''")}', '1'), ('{second.Replace("'", "''")}', '2')");
        try
        {
            await using var server = await AutomationServer.StartAsync();
            var connection = await ConnectionAsync(server, allowWrites: true);
            var data = server.Server.Get<IDataConnections>();
            var rows = await data.ReadAsync(connection, new DataQuery { Unattended = true, Table = table, Limit = 10, KeyColumn = "nr", OrderBy = "nr" });
            Assert.Equal(2, rows.Keys!.Distinct().Count());
            foreach (var key in rows.Keys!) Assert.Equal(1, await data.CountAsync(connection, table, new Dictionary<string, string> { ["nr"] = key! }));
            var one = new DataWrite { Kind = DataWriteKind.Update, Table = table, Single = true, Key = new Dictionary<string, string> { ["nr"] = rows.Keys![0]! }, Values = new Dictionary<string, string> { ["artikel"] = "erledigt" } };
            Assert.Equal(1, await data.WriteAsync(connection, one));
            Assert.Equal("1", await ScalarAsync($"SELECT COUNT(*)::text FROM {table} WHERE artikel = 'erledigt'"));
            Assert.Equal(0, await data.WriteAsync(connection, one with { Kind = DataWriteKind.Delete, Key = new Dictionary<string, string> { ["artikel"] = "gibt es nicht" } }));
        }
        finally
        {
            await ExecuteAsync($"DROP TABLE {table}");
        }
    }

    [Fact]
    public async Task Several_rows_are_left_alone_when_one_was_meant()
    {
        if (TestDatabases.Postgres is null) return;
        var table = $"mehrere_{Guid.NewGuid():N}"[..20];
        await ExecuteAsync($"CREATE TABLE {table} (nr int, artikel text); INSERT INTO {table} VALUES (1, 'a'), (1, 'b')");
        try
        {
            await using var server = await AutomationServer.StartAsync();
            var connection = await ConnectionAsync(server, allowWrites: true);
            Assert.Equal(2, await server.Server.Get<IDataConnections>().WriteAsync(connection, new DataWrite { Kind = DataWriteKind.Delete, Table = table, Single = true, Key = new Dictionary<string, string> { ["nr"] = "1" } }));
            Assert.Equal("2", await ScalarAsync($"SELECT COUNT(*)::text FROM {table}"));
        }
        finally
        {
            await ExecuteAsync($"DROP TABLE {table}");
        }
    }

    [Theory]
    [InlineData(RowSelection.Flag, "timestamp")]
    [InlineData(RowSelection.Delete, "timestamptz")]
    [InlineData(RowSelection.Flag, "double precision")]
    public async Task An_exact_key_prints_a_row_once(RowSelection selection, string type)
    {
        if (TestDatabases.Postgres is null) return;
        var table = $"einmal_{Guid.NewGuid():N}"[..20];
        var key = type == "double precision" ? "0.30000000000000004" : "2026-05-31 10:00:00.123456";
        await ExecuteAsync($"CREATE TABLE {table} (nr {type} PRIMARY KEY, artikel text, menge int, status int, gedruckt text); INSERT INTO {table} VALUES ('{key}', '4711', 1, NULL, NULL)");
        try
        {
            await using var server = await AutomationServer.StartAsync();
            var connection = await ConnectionAsync(server, allowWrites: true);
            var definition = server.Folder() with
            {
                Source = new SourceDefinition { Kind = SourceKind.Database, Database = new DatabaseTableSource { ConnectionId = connection, Table = table, Selection = selection, KeyColumn = "nr", FlagColumn = "status", PollSeconds = 1 } },
                Repeats = RepeatHandling.Print,
                Reply = new ReplyDefinition { Database = new DatabaseReply { On = ReplyOn.Success, ConnectionId = connection, Table = table, KeyColumn = "nr", KeyValue = "{nr}", Values = new Dictionary<string, string> { ["gedruckt"] = "ja" } } },
            };
            Assert.True((bool)(await server.Admin.PostAsync("/automations/test-source", new { definition }).Ok())["ok"]!);
            var (id, _) = await server.ActivateAsync(definition);
            await AutomationServer.UntilAsync(async () => await ScalarAsync($"SELECT COUNT(*)::text FROM {table} WHERE status IS NULL") == "0", "Zeile erledigt");
            if (selection == RowSelection.Flag) Assert.Equal("1ja", await ScalarAsync($"SELECT status || gedruckt FROM {table}"));
            await Task.Delay(2500);
            Assert.Single(await server.RunsAsync(id));
            Assert.Equal(1, server.Device.Labels);
        }
        finally
        {
            await ExecuteAsync($"DROP TABLE {table}");
        }
    }

    [Fact]
    public async Task Writing_needs_the_permission_of_the_connection()
    {
        await using var server = await AutomationServer.StartAsync();
        var connection = await server.ConnectionAsync(allowWrites: false);
        await server.Server.Get<IDataConnections>().WriteAsync(connection, new DataWrite { Kind = DataWriteKind.Insert, Table = "x", Values = new Dictionary<string, string> { ["a"] = "1" } }).Throws(VariablesErrors.WritesNotAllowed);
        await server.Admin.PostAsync("/automations", new { name = "Kennzeichen", definition = Flag(server, connection) }).Ok(HttpStatusCode.Created);
        var created = (await server.Admin.GetAsync("/automations").Ok())["items"]![0]!;
        var answer = await server.Admin.PostAsync($"/automations/{(string)created["id"]!}/activate", new { version = (int)created["version"]!, trial = false }).Fails(AutomationErrors.Incomplete);
        Assert.Equal(["variables.writesNotAllowed"], answer.FieldErrors("source.database.connectionId"));
    }

    private static AutomationDefinition Flag(AutomationServer server, string connection) => server.Folder() with
    {
        Source = new SourceDefinition { Kind = SourceKind.Database, Database = new DatabaseTableSource { ConnectionId = connection, Table = "x", Selection = RowSelection.Flag, KeyColumn = "nr", FlagColumn = "status" } },
    };

    private static async Task<string> ConnectionAsync(AutomationServer server, bool allowWrites)
    {
        var real = new NpgsqlConnectionStringBuilder(TestDatabases.Postgres);
        return (string)(await server.Admin.PostAsync("/connections", new
        {
            name = "Echt", kind = "postgreSql", allowWrites, targets = new[] { new { server = real.Host, port = real.Port, database = real.Database, authentication = string.IsNullOrEmpty(real.Password) ? "none" : "password", userName = real.Username, password = real.Password } },
        }).Ok())["id"]!;
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(TestDatabases.Postgres);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(TestDatabases.Postgres);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (string?)await command.ExecuteScalarAsync();
    }
}
