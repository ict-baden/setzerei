// SPDX-License-Identifier: MIT
using System.Globalization;
using Setzerei.Core;

namespace Setzerei.Hosting;

/// <summary>Sprache einer Anfrage nach <c>Accept-Language</c>, für die wenigen Texte, die der Server selbst schreibt.</summary>
internal static class RequestLanguage
{
    /// <summary>Erste angebotene Sprache der Setzerei, sonst Englisch.</summary>
    public static string Of(HttpContext context) =>
        context.Request.Headers.AcceptLanguage.ToString().Split(',').Select(l => ProductInfo.MatchLanguage(l.Split(';')[0].Trim())).FirstOrDefault(l => l is not null) ?? "en";

    /// <summary>
    /// Stellt für die Dauer eines Endpunkts die Sprache um, in der Plakette seine Meldungen schreibt (Datenfehler, Hinweise). Zahlen- und
    /// Datumsformate bleiben unberührt.
    /// </summary>
    public static async ValueTask<object?> Apply(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(Of(context.HttpContext)); // gilt nur für diesen Ablauf und was er aufruft
        return await next(context);
    }
}
