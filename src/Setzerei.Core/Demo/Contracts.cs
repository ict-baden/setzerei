// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Security;

namespace Setzerei.Core.Demo;

/// <summary>
/// Legt Beispieldaten eines Moduls an, wenn der Server mit <c>--demo</c> und leerer Datenbank startet. Klassen mit leerem Konstruktor werden
/// gefunden. Daten nur über die Dienste des Moduls anlegen, dann stimmen Prüfung, Verlauf und Rechte.
/// </summary>
public interface IDemoSeeder
{
    /// <summary>Reihenfolge: Konten 0, Ablage 100, Freigabe 200, Netzlaufwerk 250, Drucker 300, Computer 320, Variablen 400, Webanwendungen 500, Automatik 600, Abgleich und Übernahme 700, Aufträge 900, Verlauf 910, Ausführungen 950.</summary>
    int Order { get; }

    /// <summary>Legt die Daten an. Drucker nur als <see cref="DemoContext.AddPrinter"/>, nie echte Adressen.</summary>
    Task SeedAsync(DemoContext context, CancellationToken ct);
}

/// <summary>Beispielkonten; das Kennwort ist für alle gleich und steht beim Start auf der Konsole.</summary>
public static class DemoAccounts
{
    /// <summary>Kennwort aller Beispielkonten. Die Demo hört nur auf dem eigenen Rechner.</summary>
    public const string Password = "setzerei-demo";

    /// <summary>Administrator.</summary>
    public const string Administrator = "admin";

    /// <summary>Gestaltet Vorlagen.</summary>
    public const string Designer = "greta";

    /// <summary>Gibt Vorlagen frei.</summary>
    public const string Approver = "frank";

    /// <summary>Druckt im Lager.</summary>
    public const string Operator = "lena";

    /// <summary>Sieht nur zu.</summary>
    public const string Viewer = "viktor";
}

/// <summary>Was ein <see cref="IDemoSeeder"/> braucht.</summary>
public sealed class DemoContext(IServiceProvider services, DemoPrinters printers)
{
    /// <summary>Dienste des Servers.</summary>
    public IServiceProvider Services { get; } = services;

    /// <summary>Ein Dienst des Servers.</summary>
    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>Der Server selbst mit allen Rechten.</summary>
    public IAccess System => Get<IAccessFactory>().System("Demo");

    /// <summary>Kennungen der Beispielkonten nach Anmeldename.</summary>
    public IDictionary<string, string> UserIds { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Kennungen der Beispielgruppen nach Name.</summary>
    public IDictionary<string, string> GroupIds { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Handelt als Beispielkonto, damit Verlauf und Vorlagen glaubwürdige Namen tragen.</summary>
    public async Task<IAccess> AsAsync(string userName, CancellationToken ct = default) =>
        await Get<IAccessFactory>().ForUserAsync(UserIds[userName], ct) ?? throw new InvalidOperationException($"Beispielkonto „{userName}“ fehlt.");

    /// <summary>Startet einen simulierten Drucker, der bis zum Ende der Demo läuft; seine <see cref="PrinterSimulator.Address"/> eintragen.</summary>
    public PrinterSimulator AddPrinter(string name) => printers.Add(name);

    /// <summary>Behält etwas, das die Demo bis zu ihrem Ende braucht, zum Beispiel einen simulierten zweiten Server oder Computer.</summary>
    internal T Keep<T>(T companion) where T : IAsyncDisposable => printers.Keep(companion);
}

/// <summary>Simulierte Drucker und andere Gegenstellen der laufenden Demo.</summary>
public sealed class DemoPrinters : IAsyncDisposable
{
    private readonly List<PrinterSimulator> _printers = [];
    private readonly List<IAsyncDisposable> _companions = [];

    /// <summary>Laufende Simulatoren.</summary>
    public IReadOnlyList<PrinterSimulator> All
    {
        get
        {
            lock (_printers) return [.. _printers];
        }
    }

    /// <summary>Beendet alle.</summary>
    public async ValueTask DisposeAsync()
    {
        IAsyncDisposable[] companions;
        lock (_printers) companions = [.. _companions];
        foreach (var companion in companions) await companion.DisposeAsync(); // zuerst: Sie benutzen die Drucker
        foreach (var printer in All) await printer.DisposeAsync();
    }

    internal T Keep<T>(T companion) where T : IAsyncDisposable
    {
        lock (_printers) _companions.Add(companion);
        return companion;
    }

    internal PrinterSimulator Add(string name)
    {
        var printer = PrinterSimulator.Start(name);
        lock (_printers) _printers.Add(printer);
        return printer;
    }
}
