// SPDX-License-Identifier: MIT
using Setzerei.Core.Data;

namespace Setzerei.Core.Printing;

/// <summary>
/// Weg über einen anderen Computer. Übertragen wird dort, auch wenn dieser Server inzwischen neu startet; deshalb lässt sich ein begonnener
/// Auftrag wieder aufnehmen.
/// </summary>
internal interface IRemotePrintTransport : IPrintTransport
{
    /// <summary>
    /// Gehört zum Wechsel eines Auftrags auf <c>sending</c> und läuft in dessen Transaktion, auch wenn der Weg nicht über einen Computer
    /// führt: Frühere Übertragungen dieses Auftrags zählen ab jetzt nicht mehr. Eine eigene Verbindung wird dabei zum Senden freigegeben.
    /// </summary>
    /// <returns><c>false</c>, wenn die Verbindung nicht mehr bereit ist und der Auftrag deshalb nicht beginnen darf.</returns>
    Task<bool> BeginAsync(DbTx tx, string jobId, IPrintLink link);

    /// <summary>
    /// Stellt fest, was aus einem Auftrag wurde, der noch auf <c>sending</c> steht. Kehrt zurück, wenn alles übertragen ist, wirft sonst
    /// <see cref="TransportException"/> wie <see cref="IPrintLink.SendAsync"/>, und <see cref="TransportPendingException"/>, wenn die Antwort
    /// noch aussteht und hier niemand mehr warten kann.
    /// </summary>
    Task ResumeAsync(string jobId, CancellationToken abort);
}

/// <summary>Die Übertragung läuft anderswo weiter, ihr Ausgang ist hier nicht mehr zu erfahren. Der Auftrag bleibt auf <c>sending</c>; wer als Nächster das Alleinrecht hat, fragt nach.</summary>
internal sealed class TransportPendingException() : Exception("Das Ergebnis der Übertragung steht noch aus.");
