// SPDX-License-Identifier: MIT
using Setzerei.Core;

namespace Setzerei.Api;

/// <summary>
/// Endpunkte eines Moduls unter <c>/api/v1</c>. Klassen mit leerem Konstruktor im Host werden gefunden. Jeder Endpunkt nennt seinen Zugang
/// mit <see cref="EndpointRules.Require{T}"/>, <see cref="EndpointRules.SignedIn{T}"/> oder <see cref="EndpointRules.Anonymous{T}"/>; ohne
/// startet der Server nicht.
/// </summary>
public interface IApiModule
{
    /// <summary>Meldet die Endpunkte an; <paramref name="api"/> ist die Gruppe <c>/api/v1</c>.</summary>
    void Map(IEndpointRouteBuilder api);
}

/// <summary>Zugang zu einem Endpunkt. Die Dienste in Core prüfen unabhängig davon noch einmal.</summary>
/// <param name="AllowAnonymous">Ohne Anmeldung erreichbar.</param>
/// <param name="AnyOf">Eines dieser Rechte genügt; leer = jeder Angemeldete.</param>
internal sealed record EndpointAccess(bool AllowAnonymous, IReadOnlyList<string> AnyOf);

/// <summary>Ausnahmen eines Endpunkts von den allgemeinen Regeln.</summary>
internal sealed record EndpointException(EndpointExceptionKind Kind);

/// <summary>Arten von Ausnahmen.</summary>
internal enum EndpointExceptionKind
{
    /// <summary>Auch vor der Einrichtung erreichbar.</summary>
    DuringSetup,

    /// <summary>Auch erreichbar, solange das Kennwort geändert werden muss.</summary>
    PasswordPending,

    /// <summary>Nimmt große Anfragen an (Hochladen).</summary>
    LargeBody,

    /// <summary>Rücksprung von einer fremden Seite: ohne Prüfung auf <c>X-Setzerei</c>.</summary>
    CrossSite,

    /// <summary>Auch mit der beschränkten Sitzung eines gemeinsamen Geräts erreichbar.</summary>
    LimitedSession,

    /// <summary>Prüft einen eigenen Schlüssel statt der Anmeldung; Kopf <c>Authorization</c> und Cookie bleiben hier ohne Wirkung.</summary>
    OwnKey,
}

/// <summary>Angaben an Endpunkten.</summary>
public static class EndpointRules
{
    /// <summary>Verlangt eines dieser allgemeinen Rechte (<see cref="Core.Security.Permissions"/>).</summary>
    public static T Require<T>(this T builder, params string[] anyOf) where T : IEndpointConventionBuilder
    {
        if (anyOf.Length == 0) throw new ArgumentException("Mindestens ein Recht nennen.", nameof(anyOf));
        return builder.WithMetadata(new EndpointAccess(false, anyOf));
    }

    /// <summary>Jeder Angemeldete; Rechte an Ordnern und Druckergruppen prüft der Dienst.</summary>
    public static T SignedIn<T>(this T builder) where T : IEndpointConventionBuilder => builder.WithMetadata(new EndpointAccess(false, []));

    /// <summary>Ohne Anmeldung. Nur für das, was die Anmeldeseite braucht.</summary>
    public static T Anonymous<T>(this T builder) where T : IEndpointConventionBuilder => builder.WithMetadata(new EndpointAccess(true, []));

    /// <summary>Nimmt Anfragen bis <see cref="SetzereiOptions.MaxRequestMegabytes"/> an; sonst gilt 1 MiB.</summary>
    public static T LargeBody<T>(this T builder) where T : IEndpointConventionBuilder => builder.Except(EndpointExceptionKind.LargeBody);

    internal static T Except<T>(this T builder, EndpointExceptionKind kind) where T : IEndpointConventionBuilder => builder.WithMetadata(new EndpointException(kind));

    internal static bool Allows(this Endpoint endpoint, EndpointExceptionKind kind) => endpoint.Metadata.GetOrderedMetadata<EndpointException>().Any(e => e.Kind == kind);
}
