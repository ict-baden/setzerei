// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Setzerei.Core.Audit;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;

namespace Setzerei.Core.Security;

/// <summary>Ergebnis einer Anmeldung: Schlüssel für das Cookie und Sitzung.</summary>
internal sealed record StartedSession(string Key, string SessionId, string UserId, DateTimeOffset ExpiresAt);

/// <summary>Anbieter für die Anmeldeseite.</summary>
public sealed record LoginProviderInfo(string Id, string Name, LoginProviderKind Kind);

/// <summary>Anmeldung mit eigenem Konto oder über einen Anbieter.</summary>
internal sealed class SignInService(
    Db db, AccountSync accounts, PasswordHasher hasher, SessionService sessions, LoginThrottle throttle, LoginFailures failures, ISecretProtector secrets, IAuditLog audit, ISettings settings, Clock clock,
    IEnumerable<ILoginProviderSource> providers, ILogger<SignInService> log) : IReauthentication
{
    private const string SignOutPurpose = "security.signOut";

    private long _succeeded;
    private long _failed;

    /// <summary>Gelungene Anmeldungen seit dem Start.</summary>
    public long Succeeded => Interlocked.Read(ref _succeeded);

    /// <summary>Abgewiesene Anmeldungen seit dem Start.</summary>
    public long Failed => Interlocked.Read(ref _failed);

    /// <summary>Eingeschaltete Anbieter. Eine gestörte Quelle verhindert nicht die Anmeldung mit eigenen Konten.</summary>
    public async Task<IReadOnlyList<ILoginProvider>> ProvidersAsync(CancellationToken ct = default)
    {
        var result = new List<ILoginProvider>();
        foreach (var source in providers)
        {
            try
            {
                result.AddRange(await source.GetAsync(ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Anmeldeanbieter von {Source} sind nicht verfügbar.", source.GetType().Name);
            }
        }
        return result;
    }

    /// <summary>
    /// Meldet mit Name und Kennwort an. Unbekanntes, gesperrtes Konto und falsches Kennwort sind nach außen nicht zu unterscheiden,
    /// auch nicht an der Dauer.
    /// </summary>
    public async Task<StartedSession> SignInAsync(string? userName, string? password, string? providerId, ClientInfo client, CancellationToken ct = default, SessionLimit? limit = null)
    {
        var attempt = await throttle.EnterAsync(client.Address, userName ?? "", ct);
        try
        {
            var result = await (string.IsNullOrEmpty(providerId) || providerId == UserRow.LocalSource
                ? LocalAsync(userName ?? "", password ?? "", client, limit, ct)
                : ByProviderAsync(userName ?? "", password ?? "", providerId, client, limit, ct));
            attempt.Succeeded();
            Interlocked.Increment(ref _succeeded);
            return result;
        }
        catch (ApiException ex)
        {
            Interlocked.Increment(ref _failed);
            log.LogInformation("Anmeldung abgewiesen ({Address}): {Reason}", client.Address, ex.Key);
            throw;
        }
    }

    /// <summary>Meldet eine vom Anbieter bestätigte Person an und gleicht Konto und Gruppen ab.</summary>
    public async Task<StartedSession> SignInAsync(ExternalIdentity identity, ClientInfo client, CancellationToken ct = default, SessionLimit? limit = null)
    {
        var limits = await settings.GetAsync<SessionSettings>(ct);
        var hint = identity.SignOutHint is { } text ? secrets.Protect(SignOutPurpose, text) : null;
        try
        {
            var result = await db.WriteAsync(async tx =>
            {
                var (user, _) = await accounts.ApplyAsync(tx, identity);
                if (user.Status != "active") throw SecurityErrors.InvalidCredentials.Error();
                return await StartAsync(tx, user, identity.ProviderId, client, limits, hint, limit);
            }, ct);
            Interlocked.Increment(ref _succeeded);
            return result;
        }
        catch (ApiException ex)
        {
            Interlocked.Increment(ref _failed);
            await audit.WriteAsync(Actor.Anonymous(client.Address), new AuditEntry("security", "session.failed") { Success = false, Details = new { provider = identity.ProviderId, userName = identity.UserName, reason = ex.Key } }, ct);
            throw;
        }
    }

    /// <summary>
    /// Beginnt in der laufenden Transaktion eine beschränkte Sitzung für jemanden, der sich anders ausgewiesen hat (Kurzcode, Ausweis, Einmal-Link).
    /// Die Prüfung ist Sache des Aufrufers; hier zählt nur noch, dass es das Konto gibt und es nicht gesperrt ist.
    /// </summary>
    public async Task<StartedSession?> StartLimitedAsync(DbTx tx, string userId, string method, SessionLimit limit, ClientInfo client)
    {
        if (await AccountStore.FindAsync(tx, userId) is not { IsLocked: false } user) return null;
        var started = await StartAsync(tx, user, null, client, await settings.GetAsync<SessionSettings>(tx), null, limit, method);
        tx.AfterCommit(() => Interlocked.Increment(ref _succeeded));
        return started;
    }

    /// <summary>Beendet die Sitzung und liefert, falls der Anbieter das wünscht, die Adresse zum Abmelden dort.</summary>
    /// <param name="access">Angemeldeter.</param>
    /// <param name="sessionId">Sitzung.</param>
    /// <param name="returnTo">Adresse, zu der der Anbieter danach zurückschickt.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<Uri?> SignOutAsync(IAccess access, string sessionId, Uri returnTo, CancellationToken ct = default)
    {
        var (providerId, cipher) = await sessions.ProviderOfAsync(sessionId, ct);
        await sessions.EndAsync(access, sessionId, ownOnly: true, ct);
        if (providerId is null || (await ProvidersAsync(ct)).FirstOrDefault(p => p.Id == providerId) is not ISignOutProvider provider) return null;
        string? hint = null;
        try
        {
            hint = cipher is null ? null : secrets.Unprotect(SignOutPurpose, cipher);
        }
        catch (ApiException)
        {
            // Nach einem Wechsel des Hauptschlüssels fragt der Anbieter eben selbst nach, wer sich abmeldet.
        }
        return await provider.SignOutAsync(hint, returnTo, ct);
    }

    public async Task ConfirmAsync(IAccess access, string password, CancellationToken ct = default)
    {
        var userId = access.Actor.UserId ?? throw SecurityErrors.ReauthenticationUnsupported.Error();
        var attempt = await throttle.EnterAsync(access.Actor.Address, userId, ct);
        var user = await db.ReadAsync(r => AccountStore.FindAsync(r, userId), ct) ?? throw SecurityErrors.SignInRequired.Error();
        if (user.IsLocal)
        {
            await failures.RequireAllowedAsync(user.Id, access.Actor.Address, ct);
            var correct = password.Length <= PasswordRules.MaxLength && await hasher.VerifyAsync(user.PasswordHash, password, ct);
            if (!correct || user.IsLocked)
            {
                if (!correct) await failures.CountAsync(user, access.Actor.Address, "reauthentication", ct);
                throw SecurityErrors.InvalidCredentials.Error();
            }
        }
        else
        {
            if ((await ProvidersAsync(ct)).FirstOrDefault(p => p.Id == user.Source) is not IPasswordLoginProvider provider) throw SecurityErrors.ReauthenticationUnsupported.Error();
            var identity = await provider.AuthenticateAsync(user.UserName, password, ct);
            if (identity is null || identity.Subject != user.ExternalId || user.IsLocked) throw SecurityErrors.InvalidCredentials.Error();
        }
        attempt.Succeeded();
    }

    /// <inheritdoc/>
    public async Task<ReauthenticationMethod> MethodAsync(IAccess access, CancellationToken ct = default)
    {
        if (access.Actor.UserId is not { } userId || await db.ReadAsync(r => AccountStore.FindAsync(r, userId), ct) is not { } user) return ReauthenticationMethod.None;
        if (user.IsLocal) return ReauthenticationMethod.Password;
        return (await ProvidersAsync(ct)).FirstOrDefault(p => p.Id == user.Source) switch { IPasswordLoginProvider => ReauthenticationMethod.Password, IRedirectLoginProvider => ReauthenticationMethod.Redirect, _ => ReauthenticationMethod.None };
    }

    /// <inheritdoc/>
    public async Task ConfirmAsync(IAccess access, ReauthenticationProof proof, CancellationToken ct = default)
    {
        if (proof.Confirmation is not { Length: > 0 and <= 200 } token)
        {
            await ConfirmAsync(access, proof.Password ?? "", ct);
            return;
        }
        var used = await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM security_confirmations WHERE id = @id AND user_id = @user AND expires_at > @now", new { id = ConfirmationId(token), user = access.Actor.UserId, now = clock.UnixMs }), ct);
        if (used != 1) throw SecurityErrors.InvalidCredentials.Error();
    }

    /// <summary>Anbieter, bei dem sich der Handelnde zum Bestätigen noch einmal anmeldet.</summary>
    public async Task<IRedirectLoginProvider> ConfirmingProviderAsync(IAccess access, CancellationToken ct = default)
    {
        var user = access.Actor.UserId is { } id ? await db.ReadAsync(r => AccountStore.FindAsync(r, id), ct) : null;
        return (await ProvidersAsync(ct)).OfType<IRedirectLoginProvider>().FirstOrDefault(p => user is not null && p.Id == user.Source) ?? throw SecurityErrors.ReauthenticationUnsupported.Error();
    }

    /// <summary>
    /// Der Anbieter hat eine Person noch einmal bestätigt. Es muss dieselbe sein, und sie muss sich nach <paramref name="startedAt"/>
    /// ausgewiesen haben. Liefert die Bestätigung für <see cref="ReauthenticationProof.Confirmation"/>.
    /// </summary>
    public async Task<string> ConfirmIdentityAsync(string userId, ExternalIdentity identity, DateTimeOffset startedAt, CancellationToken ct = default)
    {
        var user = await db.ReadAsync(r => AccountStore.FindAsync(r, userId), ct);
        if (user is null || user.IsLocked || user.Source != identity.ProviderId || user.ExternalId != identity.Subject) throw SecurityErrors.OtherIdentity.Error();
        // Die Uhr des Anbieters darf etwas nachgehen.
        if (identity.AuthenticatedAt is { } at && at < startedAt.AddMinutes(-1)) throw SecurityErrors.ExternalSignInFailed.Error();
        var token = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("DELETE FROM security_confirmations WHERE user_id = @userId OR expires_at <= @now", new { userId, now = clock.UnixMs });
            await tx.ExecuteAsync("INSERT INTO security_confirmations (id, user_id, expires_at) VALUES (@id, @userId, @expires)", new { id = ConfirmationId(token), userId, expires = clock.Now + ConfirmationTime });
        }, ct);
        return token;
    }

    /// <summary>So lange gilt eine Bestätigung.</summary>
    public static readonly TimeSpan ConfirmationTime = TimeSpan.FromMinutes(5);

    private static string ConfirmationId(string token) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    private async Task<StartedSession> LocalAsync(string userName, string password, ClientInfo client, SessionLimit? limit, CancellationToken ct)
    {
        var limits = await settings.GetAsync<SessionSettings>(ct);
        var readable = userName.Length is > 0 and <= 200 && !userName.Contains('\0') && password.Length is > 0 and <= PasswordRules.MaxLength;
        var user = readable ? await db.ReadAsync(r => AccountStore.FindByNameAsync(r, userName), ct) : null;
        if (user is { IsLocal: false }) user = null;
        var correct = await hasher.VerifyAsync(user?.PasswordHash, readable ? password : "", ct);
        var blocked = user is not null && (user.IsLocked || await failures.IsBlockedAsync(user.Id, client.Address, ct));
        if (user is null || !correct || blocked)
        {
            if (user is null) await FailedAsync(null, client, "unknown", ct);
            else if (blocked) await FailedAsync(user, client, "locked", ct);
            else await failures.CountAsync(user, client.Address, "password", ct);
            throw SecurityErrors.InvalidCredentials.Error();
        }
        var rehashed = hasher.NeedsRehash(user.PasswordHash!) ? await hasher.HashAsync(password, ct) : null;
        return await db.WriteAsync(async tx =>
        {
            // Zwischen Prüfung und Transaktion kann das Konto gesperrt oder das Kennwort geändert worden sein.
            var current = await AccountStore.FindAsync(tx, user.Id);
            if (current is null || current.IsLocked || current.PasswordHash != user.PasswordHash) throw SecurityErrors.InvalidCredentials.Error();
            if (rehashed is not null) await tx.ExecuteAsync("UPDATE security_users SET password_hash = @rehashed WHERE id = @Id", new { rehashed, user.Id });
            return await StartAsync(tx, current, null, client, limits, null, limit);
        }, ct);
    }

    private async Task<StartedSession> ByProviderAsync(string userName, string password, string providerId, ClientInfo client, SessionLimit? limit, CancellationToken ct)
    {
        if ((await ProvidersAsync(ct)).FirstOrDefault(p => p.Id == providerId) is not IPasswordLoginProvider provider || userName.Length is 0 or > 200 || password.Length is 0 or > PasswordRules.MaxLength)
        {
            await FailedAsync(null, client, "unknown", ct);
            throw SecurityErrors.InvalidCredentials.Error();
        }
        var identity = await provider.AuthenticateAsync(userName, password, ct);
        if (identity is null)
        {
            await FailedAsync(null, client, "password", ct, providerId);
            throw SecurityErrors.InvalidCredentials.Error();
        }
        return await SignInAsync(identity, client, ct, limit);
    }

    private async Task<StartedSession> StartAsync(DbTx tx, UserRow user, string? provider, ClientInfo client, SessionSettings limits, string? signOutHint = null, SessionLimit? limit = null, string? method = null)
    {
        var now = clock.Now;
        var (id, key) = await sessions.CreateAsync(tx, user.Id, provider, client, signOutHint, limit);
        await tx.ExecuteAsync("UPDATE security_users SET last_login_at = @now WHERE id = @Id", new { now, user.Id });
        if (method is null) await LoginFailures.ClearAsync(tx, user.Id, client.Address);
        await audit.AppendAsync(tx, new Actor(user.Id, user.DisplayName, ActorKind.User, client.Address, null),
            new AuditEntry("security", "session.created") { Target = new AuditTarget("user", user.Id, user.UserName), Details = provider is null && limit is null ? null : new { provider, purpose = limit?.Purpose, device = limit?.DeviceId, method } });
        return new StartedSession(key, id, user.Id, now.AddHours(limits.MaxHours));
    }

    // Bei unbekannten Namen steht der Name nicht im Verlauf: Oft ist es ein versehentlich dort eingetipptes Kennwort.
    private Task FailedAsync(UserRow? user, ClientInfo client, string reason, CancellationToken ct, string? provider = null) =>
        audit.WriteAsync(Actor.Anonymous(client.Address), LoginFailures.Entry(user, reason, provider), ct);
}
