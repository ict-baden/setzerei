// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using Setzerei.Core.Audit;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Automation;

/// <summary>Eine Eingabe, wie sie über HTTP ankommt.</summary>
public sealed record HttpInput
{
    /// <summary>Kennung der Automatik aus der Adresse.</summary>
    public required string AutomationId { get; init; }

    /// <summary>Schlüssel aus <c>Authorization: Bearer</c> oder <c>X-Api-Key</c>.</summary>
    public string? Key { get; init; }

    /// <summary>Adresse des Absenders.</summary>
    public string? Address { get; init; }

    /// <summary>Inhalt.</summary>
    public required byte[] Bytes { get; init; }

    /// <summary>Dateiname, wenn der Absender einen nennt.</summary>
    public string? Name { get; init; }

    /// <summary>Angaben aus der Adresse.</summary>
    public IReadOnlyDictionary<string, string> Query { get; init; } = new Dictionary<string, string>();

    /// <summary>Schlüssel gegen Wiederholung (<c>Idempotency-Key</c>).</summary>
    public string? IdempotencyKey { get; init; }
}

/// <summary>
/// HTTP-Eingang. Jede Automatik hat ihren eigenen Schlüssel; er öffnet nur diese eine und gilt sonst nirgends. Angenommen wird auf jedem Knoten,
/// verarbeitet auf dem, der die Automatik hält.
/// </summary>
internal sealed class InboundService(ActiveStore active, RunStore runs, Answers answers, Runner runner, LoginThrottle throttle, IAuditLog audit, ISettings settings, Clock clock)
{
    /// <summary>Prüft Schlüssel und Adresse, bevor der Inhalt gelesen wird; liefert die größte erlaubte Länge.</summary>
    public async Task<long> AuthorizeAsync(string automationId, string? key, string? address, CancellationToken ct = default)
    {
        await FindAsync(automationId, key, address, ct); // wirft
        return (await settings.GetAsync<AutomationRunSettings>(ct)).MaxInputMegabytes * 1024L * 1024;
    }

    /// <summary>Nimmt eine Eingabe an und wartet auf das Ergebnis, so weit die Automatik es will.</summary>
    public async Task<InputAnswer> ReceiveAsync(HttpInput input, CancellationToken ct = default)
    {
        var (automation, old) = await FindAsync(input.AutomationId, input.Key, input.Address, ct);
        await active.KeyUsedAsync(automation, old, ct);
        if (!automation.Enabled) throw AutomationErrors.NotRunning.Error();
        if (input.IdempotencyKey?.Length > 200) throw CommonErrors.BadRequest.With(("name", "Idempotency-Key"));
        // Fehlt das Konto, würde die Eingabe nur liegen bleiben; das soll der Absender gleich wissen.
        await runner.AccessAsync(automation.Definition.RunAs, ct);
        var accepted = await runs.AddAsync(automation.Id, automation.Repeats,
        [
            new Delivery { Key = "http:" + Ids.New(), Bytes = input.Bytes, Name = input.Name, Sender = input.Address, Extra = input.Query, SenderKey = input.IdempotencyKey },
        ], null, ct);
        return await answers.AnswerAsync(automation, accepted[0].RunId, null, ct);
    }

    /// <summary>Automatik zu Kennung und Schlüssel, und ob es noch der vorherige Schlüssel war.</summary>
    private async Task<(ActiveAutomation Automation, bool Old)> FindAsync(string id, string? key, string? address, CancellationToken ct)
    {
        var automation = id.Length <= 64 ? await active.FindAsync(id, ct) : null;
        if (automation is { Definition.Source: { Kind: SourceKind.Http } source, KeyHash: { } hash } && key is { Length: > 40 and < 100 } && key.StartsWith(SecretKeys.InputPrefix, StringComparison.Ordinal) && Networks.Allows(source.Http?.Networks ?? [], address))
        {
            var given = Encoding.ASCII.GetBytes(SecretKeys.Hash(key));
            if (CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(hash))) return (automation, false);
            if (automation is { OldKeyHash: { } old, OldKeyUntil: { } until } && until > clock.Now && CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(old))) return (automation, true);
        }
        await throttle.CountWrongKeyAsync(address, ct); // wirft 429
        await audit.WriteAsync(Actor.Anonymous(address), new AuditEntry("automation", "input.denied") { Success = false, Target = automation is null ? null : new AuditTarget("automation", automation.Id, automation.Name) }, ct);
        throw AutomationErrors.KeyInvalid.Error();
    }
}
