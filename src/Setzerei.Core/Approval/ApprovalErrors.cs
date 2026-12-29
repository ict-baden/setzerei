// SPDX-License-Identifier: MIT
namespace Setzerei.Core.Approval;

/// <summary>Fehler des Moduls <c>approval</c> (2500–2999).</summary>
public static class ApprovalErrors
{
    /// <summary>Die Fassung wird geprüft und lässt sich deshalb nicht ändern.</summary>
    public static readonly ErrorCode InReview = new(409, "SET-2501", "approval.inReview");

    /// <summary>Die Fassung ist nicht freigegeben und darf nicht gedruckt werden.</summary>
    public static readonly ErrorCode NotReleased = new(409, "SET-2502", "approval.notReleased");

    /// <summary>Die Freigabe ist zurückgezogen.</summary>
    public static readonly ErrorCode Withdrawn = new(409, "SET-2503", "approval.withdrawn");

    /// <summary>Eine neuere Fassung hat diese abgelöst.</summary>
    public static readonly ErrorCode Superseded = new(409, "SET-2504", "approval.superseded");

    /// <summary>Den Ablauf benutzen noch Ordner oder Dateien.</summary>
    public static readonly ErrorCode WorkflowInUse = new(409, "SET-2510", "approval.workflowInUse");

    /// <summary>In dem Schritt stehen noch Dateien.</summary>
    public static readonly ErrorCode StepInUse = new(409, "SET-2511", "approval.stepInUse");

    /// <summary>Mitgelieferte Abläufe lassen sich nicht löschen.</summary>
    public static readonly ErrorCode BuiltInWorkflow = new(409, "SET-2512", "approval.builtInWorkflow");

    /// <summary>Diesen Wechsel darf der Handelnde nicht vornehmen.</summary>
    public static readonly ErrorCode RoleMissing = new(403, "SET-2520", "approval.roleMissing");

    /// <summary>Vier-Augen-Regel: Das muss eine andere Person tun.</summary>
    public static readonly ErrorCode OtherPerson = new(403, "SET-2521", "approval.otherPerson");

    /// <summary>Schritt oder Fassung haben sich inzwischen geändert.</summary>
    public static readonly ErrorCode StateChanged = new(409, "SET-2522", "approval.stateChanged");

    /// <summary>Diesen Wechsel gibt es im Ablauf nicht (mehr).</summary>
    public static readonly ErrorCode NoTransition = new(409, "SET-2523", "approval.noTransition");

    /// <summary>Der Wechsel braucht eine Unterschrift: Kennwort oder erneute Anmeldung beim Anbieter.</summary>
    public static readonly ErrorCode SignatureRequired = new(409, "SET-2524", "approval.signatureRequired");

    /// <summary>Die erneute Anmeldung ist gescheitert.</summary>
    public static readonly ErrorCode SignatureFailed = new(403, "SET-2525", "approval.signatureFailed");

    /// <summary>Vier-Augen-Regel und Unterschrift verlangen eine Person, keinen API-Zugang.</summary>
    public static readonly ErrorCode PersonRequired = new(403, "SET-2526", "approval.personRequired");

    /// <summary>Der Ablauf wurde geändert, seit die Regeln und der Satz der Unterschrift angezeigt wurden.</summary>
    public static readonly ErrorCode WorkflowChanged = new(409, "SET-2527", "approval.workflowChanged");

    /// <summary>Bilder oder Daten der Vorlage wurden ausgetauscht, seit sie angezeigt wurden.</summary>
    public static readonly ErrorCode FilesChanged = new(409, "SET-2528", "approval.filesChanged");

    /// <summary>Entwürfe verlassen einen Ordner mit Ablauf nur durch jemanden, der ihn verwaltet.</summary>
    public static readonly ErrorCode LeaveForbidden = new(409, "SET-2530", "approval.leaveForbidden");

    /// <summary>Freigegebenes kommt in einen Ordner mit anderem Ablauf nur durch jemanden, der ihn verwaltet.</summary>
    public static readonly ErrorCode EnterForbidden = new(409, "SET-2531", "approval.enterForbidden");

    /// <summary>Ein Ordner mit eigener, abweichender Einstellung kommt unter einen Ablauf nur durch jemanden, der das Ziel verwaltet.</summary>
    public static readonly ErrorCode SettingForbidden = new(409, "SET-2532", "approval.settingForbidden");

    /// <summary>Entwürfe werden in einen Ordner ohne Ablauf nur durch jemanden kopiert, der ihren Ordner verwaltet.</summary>
    public static readonly ErrorCode CopyForbidden = new(409, "SET-2533", "approval.copyForbidden");
}
