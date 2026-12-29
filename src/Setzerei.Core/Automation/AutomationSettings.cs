// SPDX-License-Identifier: MIT
namespace Setzerei.Core.Automation;

/// <summary>Was Automatiken auf diesem Server dürfen (Einstellung <c>automation.access</c>).</summary>
public sealed record AutomationAccessSettings
{
    /// <summary>Ordner, unter denen Automatiken lesen und schreiben dürfen; vollständige Pfade, auch Freigaben.</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];

    /// <summary>Adresse, auf der TCP-Eingänge hören; <c>127.0.0.1</c> = nur dieser Rechner, <c>0.0.0.0</c> = alle.</summary>
    public string TcpAddress { get; init; } = "127.0.0.1";

    /// <summary>Kleinster Port für TCP-Eingänge.</summary>
    public int TcpFrom { get; init; } = 9200;

    /// <summary>Größter Port für TCP-Eingänge.</summary>
    public int TcpTo { get; init; } = 9299;

    /// <summary>Mailserver, deren Postfächer Automatiken abrufen dürfen: Name oder Adresse mit Port, z. B. <c>imap.example.com:993</c>.</summary>
    public IReadOnlyList<string> MailServers { get; init; } = [];
}

/// <summary>Grenzen und Aufbewahrung (Einstellung <c>automation.runs</c>).</summary>
public sealed record AutomationRunSettings
{
    /// <summary>Gleichzeitig verarbeitete Eingaben dieses Servers, über alle Automatiken.</summary>
    public int Parallel { get; init; } = 4;

    /// <summary>Größte Eingabe.</summary>
    public int MaxInputMegabytes { get; init; } = 10;

    /// <summary>Ausführungen aufheben.</summary>
    public int KeepDays { get; init; } = 90;

    /// <summary>Eingaben und Werte aufheben; danach lassen sie sich nicht mehr ansehen oder noch einmal verarbeiten.</summary>
    public int KeepInputDays { get; init; } = 14;
}
