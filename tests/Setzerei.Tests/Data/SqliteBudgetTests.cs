// SPDX-License-Identifier: MIT
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Setzerei.Core.Data;

namespace Setzerei.Tests.Data;

/// <summary>Abfragen in fremden SQLite-Dateien enden mit der Frist oder dem Abbruch, gleich was sie rechnen.</summary>
public sealed class SqliteBudgetTests
{
    private const string Endless = "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT count(*) FROM c";

    [Theory]
    [InlineData(Endless)]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 2000) SELECT sum(a.x * b.x * d.x) FROM c a, c b, c d")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT max(length(replace(hex(zeroblob(250000)), '0', 'ab'))) FROM c")]
    public void Endless_queries_stop_at_the_deadline(string query)
    {
        using var budget = new SqliteBudget(TimeSpan.FromMilliseconds(300), CancellationToken.None);
        using var connection = Open();
        var watch = Stopwatch.StartNew();
        Assert.Equal(9, Assert.Throws<SqliteException>(() => Scalar(connection, query)).SqliteErrorCode);
        Assert.True(budget.Expired);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.2, 5);
    }

    [Fact]
    public void Cancelling_stops_a_running_query()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        using var budget = new SqliteBudget(TimeSpan.FromMinutes(1), cancel.Token);
        using var connection = Open();
        Assert.Throws<SqliteException>(() => Scalar(connection, Endless));
        Assert.False(budget.Expired);
    }

    /// <summary>Innerhalb einer Funktion fragt SQLite nicht nach; dort begrenzt nur die Länge der Werte.</summary>
    [Fact]
    public void Single_functions_cannot_run_for_long()
    {
        using var budget = new SqliteBudget(TimeSpan.FromMilliseconds(300), CancellationToken.None);
        using var connection = Open();
        Assert.Equal(18, Assert.Throws<SqliteException>(() => Scalar(connection, $"SELECT length(zeroblob({SqliteBudget.MaxValueBytes + 1}))")).SqliteErrorCode);
        var watch = Stopwatch.StartNew();
        foreach (var slow in new[]
        {
            "SELECT instr(hex(zeroblob(500000)), hex(zeroblob(250000)) || 'x')",
            "SELECT replace(hex(zeroblob(500000)), hex(zeroblob(250000)) || 'x', '')",
        }) Assert.Null(Record.Exception(() => Scalar(connection, slow)) is SqliteException { SqliteErrorCode: not 9 } ex ? ex : null);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 120); // allein wenige Sekunden; neben allen anderen Tests ein Vielfaches
    }

    [Fact]
    public void Connections_outside_a_budget_are_not_limited()
    {
        using (new SqliteBudget(TimeSpan.Zero, CancellationToken.None))
        {
            using var inside = Open();
            Assert.Throws<SqliteException>(() => Scalar(inside, "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 100000) SELECT count(*) FROM c"));
        }
        using var connection = Open();
        Assert.Equal(100_000L, Scalar(connection, "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 100000) SELECT count(*) FROM c"));
        Assert.Equal((long)SqliteBudget.MaxValueBytes * 2, Scalar(connection, $"SELECT length(zeroblob({SqliteBudget.MaxValueBytes * 2}))"));
    }

    private static SqliteConnection Open()
    {
        var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        return connection;
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
