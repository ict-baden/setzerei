// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Setzerei.Core.Data;

/// <summary>
/// Zeit und Größe für Abfragen in fremden SQLite-Dateien (Ablage, Datenverbindungen). SQLite rechnet im eigenen Prozess, und weder
/// <c>CommandTimeout</c> noch <c>Cancel()</c> halten in Microsoft.Data.Sqlite eine laufende Abfrage an: Ohne Budget rechnet eine endlose
/// Abfrage bis zum Neustart und belegt ihren Platz in Vorschau und Druck.
/// <para>
/// Das Budget gilt für den Faden, der es angelegt hat, und für jede SQLite-Verbindung, die er bis <see cref="Dispose"/> öffnet, auch tief in
/// Plakette. Verbindungen des Servers zur eigenen Datenbank bleiben unberührt. Nur synchron benutzen: kein <c>await</c> zwischen Anlegen und
/// Freigeben.
/// </para>
/// </summary>
internal sealed class SqliteBudget : IDisposable
{
    /// <summary>
    /// Größter Text oder Bytewert. Zwischen zwei Befehlen der virtuellen Maschine fragt SQLite nach dem Budget, innerhalb einer Funktion wie
    /// <c>replace</c> nicht. Die suchen mit quadratischem Aufwand: Bei 1 MB dauert der schlimmste Fall wenige Sekunden, bei 4 MB schon eine Minute.
    /// </summary>
    public const int MaxValueBytes = 1024 * 1024;

    private const string Library = "e_sqlite3";
    private const int StepsBetweenChecks = 1000;
    private const int LimitLength = 0, LimitSqlLength = 1, LimitAttached = 7, LimitLikePattern = 8, LimitWorkerThreads = 11;

    // Die Delegaten leben so lange wie der Prozess: SQLite merkt sich nur ihre Adressen.
    private static readonly EntryPoint Opened = OnOpened;
    private static readonly ProgressHandler Progress = OnProgress;
    private static readonly Lazy<int> Registration = new(() => sqlite3_auto_extension(Opened));

    [ThreadStatic]
    private static SqliteBudget? _current;

    private readonly SqliteBudget? _outer;
    private readonly CancellationToken _ct;
    private readonly long _milliseconds;
    private long _deadline;

    /// <summary>Beginnt ein Budget für diesen Faden.</summary>
    /// <param name="each">Zeit ab dem Öffnen je Verbindung.</param>
    /// <param name="ct">Bricht auch eine laufende Abfrage ab.</param>
    public SqliteBudget(TimeSpan each, CancellationToken ct)
    {
        if (Registration.Value != 0) throw new InvalidOperationException($"SQLite nimmt das Budget nicht an ({Registration.Value}).");
        _milliseconds = (long)each.TotalMilliseconds;
        _ct = ct;
        _deadline = Environment.TickCount64 + _milliseconds;
        _outer = _current;
        _current = this;
    }

    /// <summary>Eine Abfrage lief länger als erlaubt und wurde abgebrochen (nicht: vom Aufrufer beendet).</summary>
    public bool Expired { get; private set; }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_current == this) _current = _outer;
    }

    private static int OnOpened(nint db, nint error, nint api)
    {
        if (_current is not { } budget) return 0;
        budget._deadline = Environment.TickCount64 + budget._milliseconds;
        _ = sqlite3_limit(db, LimitLength, MaxValueBytes);
        _ = sqlite3_limit(db, LimitSqlLength, 1024 * 1024);
        _ = sqlite3_limit(db, LimitAttached, 0);
        _ = sqlite3_limit(db, LimitLikePattern, 1000);
        _ = sqlite3_limit(db, LimitWorkerThreads, 0);
        sqlite3_progress_handler(db, StepsBetweenChecks, Progress, 0);
        return 0;
    }

    /// <summary>Alles außer 0 bricht die Abfrage mit SQLITE_INTERRUPT ab.</summary>
    private static int OnProgress(nint state)
    {
        if (_current is not { } budget) return 0;
        if (budget._ct.IsCancellationRequested) return 1;
        if (Environment.TickCount64 < budget._deadline) return 0;
        budget.Expired = true;
        return 1;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EntryPoint(nint db, nint error, nint api);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ProgressHandler(nint state);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_auto_extension(EntryPoint entry);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void sqlite3_progress_handler(nint db, int steps, ProgressHandler? handler, nint state);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_limit(nint db, int id, int value);
}
