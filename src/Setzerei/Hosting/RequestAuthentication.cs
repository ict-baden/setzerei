// SPDX-License-Identifier: MIT
using Setzerei.Core.Security;

namespace Setzerei.Hosting;

/// <summary>Stellt fest, wer eine Anfrage schickt: Browser mit Cookie, Fremdprogramm mit API-Schlüssel oder angemeldetes Programm einer Person.</summary>
internal sealed class RequestAuthentication(SessionService sessions, ApiClientService clients, ProgramService programs)
{
    private const string Scheme = "Bearer ";

    /// <summary>Prüft Schlüssel oder Cookie. Ein Schlüssel muss gültig sein; ein abgelaufenes Cookie zählt wie keins.</summary>
    /// <param name="context">Anfrage.</param>
    /// <param name="background">Verlängert die Sitzung nicht.</param>
    /// <param name="ct">Abbruch.</param>
    /// <param name="recheck">Wiederholte Prüfung einer offenen Verbindung; zählt nicht als Anfrage des API-Zugangs.</param>
    public async Task<SignedIn?> CheckAsync(HttpContext context, bool background, CancellationToken ct, bool recheck = false)
    {
        var address = RequestConnection.Address(context);
        if (context.Request.Headers.Authorization is { Count: > 0 } authorization)
        {
            var text = authorization.ToString();
            var key = text.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) ? text[Scheme.Length..].Trim() : "";
            return key.StartsWith(SecretKeys.ProgramPrefix, StringComparison.Ordinal) ? await programs.AuthenticateAsync(key, address, ct) : await clients.AuthenticateAsync(key, address, recheck, ct);
        }
        return context.Request.Cookies[SessionCookie.Name] is { Length: > 0 } cookie ? await sessions.AuthenticateAsync(cookie, address, background, ct) : null;
    }
}
