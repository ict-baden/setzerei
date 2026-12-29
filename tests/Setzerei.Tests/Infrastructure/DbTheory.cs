// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Setzerei.Tests;

/// <summary>
/// Test, der gegen SQLite und – wenn <c>SETZEREI_TEST_POSTGRES</c> eine Verbindung nennt – zusätzlich gegen PostgreSQL läuft. Die Methode
/// bekommt die Datenbank als einzigen Parameter vom Typ <see cref="DatabaseKind"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
[XunitTestCaseDiscoverer("Setzerei.Tests.DbTheoryDiscoverer", "Setzerei.Tests")]
public sealed class DbTheoryAttribute : FactAttribute;

/// <summary>Erzeugt je Datenbank einen Testfall.</summary>
public sealed class DbTheoryDiscoverer(IMessageSink diagnostics) : IXunitTestCaseDiscoverer
{
    /// <inheritdoc/>
    public IEnumerable<IXunitTestCase> Discover(ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo factAttribute) =>
        TestDatabases.Kinds.Select(kind => new XunitTestCase(diagnostics, discoveryOptions.MethodDisplayOrDefault(), discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod, [kind]));
}

/// <summary>Datenbanken für Tests.</summary>
public static class TestDatabases
{
    /// <summary>Verbindung zu einem PostgreSQL nur für Tests, z. B. aus <c>tools/dev/postgres.ps1</c>.</summary>
    public static string? Postgres { get; } = Environment.GetEnvironmentVariable("SETZEREI_TEST_POSTGRES") is { Length: > 0 } text ? text : null;

    /// <summary>Datenbanken dieses Laufs.</summary>
    public static IReadOnlyList<DatabaseKind> Kinds { get; } = Postgres is null ? [DatabaseKind.Sqlite] : [DatabaseKind.Sqlite, DatabaseKind.PostgreSql];
}
