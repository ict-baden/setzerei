// SPDX-License-Identifier: MIT
namespace Setzerei.Core.Printing;

/// <summary>Abstände der Warteschlangen.</summary>
internal sealed record QueueTimes
{
    /// <summary>So oft wird in der Datenbank nachgesehen, falls eine Meldung verloren ging.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Abstand der Versuche, das Alleinrecht zu bekommen, solange Arbeit wartet.</summary>
    public TimeSpan LeaseRetry { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>So lange behält ein Sender das Alleinrecht ohne Arbeit; danach kann ein anderer Knoten es haben.</summary>
    public TimeSpan Linger { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Höchstdauer des Verbindens.</summary>
    public TimeSpan Connect { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Höchstdauer ohne Fortschritt beim Schreiben.</summary>
    public TimeSpan Progress { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>So lange wird nach dem letzten Byte auf das Schließen durch den Drucker gewartet.</summary>
    public TimeSpan CloseGrace { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Wartezeit nach dem ersten vergeblichen Versuch; verdoppelt sich bis <see cref="MaxRetry"/>.</summary>
    public TimeSpan FirstRetry { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Längste Wartezeit zwischen zwei Versuchen.</summary>
    public TimeSpan MaxRetry { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Erste Nachfrage nach dem Senden; verdoppelt sich bis <see cref="MaxRetry"/>.</summary>
    public TimeSpan FirstConfirm { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>Wartezeit auf die Antwort einer Zustandsabfrage.</summary>
    public TimeSpan StatusAnswer { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>So lange gilt ein gemeldeter Zustand des Druckers als aktuell.</summary>
    public TimeSpan StatusAge { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Wer auf Zustandsfragen nicht antwortet, wird so lange nicht mehr gefragt.</summary>
    public TimeSpan Silence { get; init; } = TimeSpan.FromMinutes(10);
}
