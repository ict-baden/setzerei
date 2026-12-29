// SPDX-License-Identifier: MIT
namespace Setzerei.Core.Security;

/// <summary>Allgemeines Recht im Katalog.</summary>
/// <param name="Key">Schlüssel, z. B. <c>library.trashRestore</c>.</param>
/// <param name="Area">Bereich für die Darstellung.</param>
/// <param name="Requires">Rechte, die der Server beim Speichern dazunimmt.</param>
/// <param name="Elevated">Kommt weitreichender Kontrolle über den Server gleich.</param>
public sealed record Permission(string Key, string Area, IReadOnlyList<string> Requires, bool Elevated)
{
    /// <summary>Textschlüssel der Bezeichnung.</summary>
    public string LabelKey => $"security.permission.{Key}";

    /// <summary>Textschlüssel der Beschreibung.</summary>
    public string DescriptionKey => $"{LabelKey}.description";
}

/// <summary>Alle allgemeinen Rechte. Neue Rechte nur hier; ein Test prüft, dass jeder Endpunkt eines davon nennt.</summary>
public static class Permissions
{
#pragma warning disable CS1591 // Die Bedeutung steht einmal, in den Sprachdateien (security.permission.<schlüssel>.description).
    public const string OverviewView = "overview.view";

    public const string LibraryDeletePublished = "library.deletePublished";
    public const string LibraryTrashView = "library.trashView";
    public const string LibraryTrashRestore = "library.trashRestore";
    public const string LibraryTrashPurge = "library.trashPurge";
    public const string LibraryImport = "library.import";

    public const string ApprovalView = "approval.view";
    public const string ApprovalManage = "approval.manage";

    public const string PrintersManage = "printers.manage";

    /// <summary>Standorte und Computer mit Agent verwalten, Einmalcodes ausgeben, Computer sperren.</summary>
    public const string PrintersComputers = "printers.computers";
    public const string PrintersManageGroups = "printers.manageGroups";
    public const string PrintersManageProfiles = "printers.manageProfiles";
    public const string PrintersDiscover = "printers.discover";

    public const string PrintSubmit = "print.submit";
    public const string PrintRaw = "print.raw";
    public const string PrintPriority = "print.priority";

    public const string HistoryViewOwn = "history.viewOwn";
    public const string HistoryViewAll = "history.viewAll";
    public const string HistoryViewValues = "history.viewValues";
    public const string HistoryReprint = "history.reprint";
    public const string HistoryExport = "history.export";
    public const string HistoryViewAlerts = "history.viewAlerts";
    public const string AuditView = "audit.view";
    public const string AuditExport = "audit.export";

    public const string ReportsView = "reports.view";
    public const string ReportsManage = "reports.manage";

    public const string WebAppsView = "webapps.view";
    public const string WebAppsManage = "webapps.manage";
    public const string WebAppsStations = "webapps.stations";
    public const string WebAppsHandOver = "webapps.handOver";

    public const string AutomationView = "automation.view";
    public const string AutomationManage = "automation.manage";
    public const string AutomationControl = "automation.control";

    public const string VariablesView = "variables.view";
    public const string VariablesManage = "variables.manage";
    public const string VariablesConnections = "variables.connections";
    public const string VariablesReplacements = "variables.replacements";

    public const string UsersView = "users.view";
    public const string UsersManage = "users.manage";
    public const string RolesManage = "roles.manage";
    public const string UsersPasswordPolicy = "users.passwordPolicy";
    public const string UsersAuthentication = "users.authentication";
    public const string UsersSessions = "users.sessions";
    public const string ApiClientsManage = "apiClients.manage";

    public const string OperationsSettings = "operations.settings";
    public const string OperationsMail = "operations.mail";
    public const string OperationsAlertsView = "operations.alertsView";
    public const string OperationsAlerts = "operations.alerts";
    public const string OperationsArchive = "operations.archive";
    public const string OperationsBackup = "operations.backup";
    public const string OperationsSync = "operations.sync";
    public const string OperationsStorage = "operations.storage";
    public const string OperationsSystem = "operations.system";
    public const string OperationsTasks = "operations.tasks";
    public const string OperationsNotices = "operations.notices";
    public const string OperationsMetrics = "operations.metrics";

    public const string ClientConnect = "client.connect";
    public const string ClientDesign = "client.design";
    public const string ClientEdit = "client.edit";
    public const string ClientPrint = "client.print";
    public const string ClientForms = "client.forms";
    public const string ClientOptions = "client.options";
#pragma warning restore CS1591

    /// <summary>Bereiche in der Reihenfolge der Darstellung.</summary>
    public static IReadOnlyList<string> Areas { get; } =
    [
        "overview", "library", "approval", "printers", "print", "history", "reports", "webapps", "automation", "variables", "users", "operations", "client",
    ];

    /// <summary>Alle Rechte in der Reihenfolge der Darstellung.</summary>
    public static IReadOnlyList<Permission> All { get; } =
    [
        P(OverviewView, "overview"),

        P(LibraryDeletePublished, "library"),
        P(LibraryTrashView, "library"),
        P(LibraryTrashRestore, "library", LibraryTrashView),
        P(LibraryTrashPurge, "library", LibraryTrashView),
        P(LibraryImport, "library"),

        P(ApprovalView, "approval"),
        P(ApprovalManage, "approval", ApprovalView),

        P(PrintersManage, "printers", PrintersDiscover),
        P(PrintersComputers, "printers"),
        P(PrintersManageGroups, "printers"),
        P(PrintersManageProfiles, "printers"),
        P(PrintersDiscover, "printers"),

        P(PrintSubmit, "print"),
        P(PrintRaw, "print", PrintSubmit),
        P(PrintPriority, "print", PrintSubmit),

        P(HistoryViewOwn, "history"),
        P(HistoryViewAll, "history", HistoryViewOwn),
        P(HistoryViewValues, "history", HistoryViewOwn),
        P(HistoryReprint, "history", HistoryViewOwn, PrintSubmit),
        P(HistoryExport, "history", HistoryViewOwn),
        P(HistoryViewAlerts, "history"),
        P(AuditView, "history"),
        P(AuditExport, "history", AuditView),

        P(ReportsView, "reports"),
        P(ReportsManage, "reports", ReportsView),

        P(WebAppsView, "webapps"),
        P(WebAppsManage, "webapps", WebAppsView),
        E(WebAppsStations, "webapps", WebAppsView),
        E(WebAppsHandOver, "webapps"),

        P(AutomationView, "automation"),
        E(AutomationManage, "automation", AutomationView),
        P(AutomationControl, "automation", AutomationView),

        P(VariablesView, "variables"),
        P(VariablesManage, "variables", VariablesView),
        E(VariablesConnections, "variables", VariablesView),
        E(VariablesReplacements, "variables", VariablesView),

        P(UsersView, "users"),
        E(UsersManage, "users", UsersView),
        E(RolesManage, "users", UsersView),
        E(UsersPasswordPolicy, "users"),
        E(UsersAuthentication, "users"),
        E(UsersSessions, "users", UsersView),
        E(ApiClientsManage, "users"),

        E(OperationsSettings, "operations"),
        P(OperationsMail, "operations"),
        P(OperationsAlertsView, "operations"),
        P(OperationsAlerts, "operations", OperationsAlertsView),
        P(OperationsArchive, "operations"),
        E(OperationsBackup, "operations"),
        E(OperationsSync, "operations"),
        P(OperationsStorage, "operations"),
        P(OperationsSystem, "operations"),
        P(OperationsTasks, "operations"),
        P(OperationsNotices, "operations"),
        P(OperationsMetrics, "operations"),

        P(ClientConnect, "client"),
        P(ClientDesign, "client", ClientConnect),
        P(ClientEdit, "client", ClientDesign, ClientConnect),
        P(ClientPrint, "client", ClientConnect),
        P(ClientForms, "client", ClientConnect),
        P(ClientOptions, "client", ClientConnect),
    ];

    private static readonly Dictionary<string, Permission> ByKey = All.ToDictionary(p => p.Key, StringComparer.Ordinal);

    /// <summary>Recht zum Schlüssel oder <c>null</c>.</summary>
    public static Permission? Find(string key) => ByKey.GetValueOrDefault(key);

    /// <summary>Ergänzt alle vorausgesetzten Rechte und sortiert nach Katalog; Unbekannte entfallen.</summary>
    public static IReadOnlyList<string> Complete(IEnumerable<string> keys)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var open = new Stack<string>(keys);
        while (open.TryPop(out var key))
        {
            if (!ByKey.TryGetValue(key, out var permission) || !result.Add(key)) continue;
            foreach (var required in permission.Requires) open.Push(required);
        }
        return [.. All.Select(p => p.Key).Where(result.Contains)];
    }

    private static Permission P(string key, string area, params string[] requires) => new(key, area, requires, false);

    private static Permission E(string key, string area, params string[] requires) => new(key, area, requires, true);
}

/// <summary>Ordner- und Druckergruppenrechte als Menge, samt der Regeln, was was einschließt.</summary>
public static class RightsCatalog
{
    /// <summary>Was ein Ordnerrecht einschließt.</summary>
    public static IReadOnlyList<FolderRight> Implied(FolderRight right) => right switch
    {
        FolderRight.See => [],
        FolderRight.Read => [FolderRight.See],
        FolderRight.ReadDrafts => [FolderRight.See, FolderRight.Read],
        FolderRight.Write => [FolderRight.See, FolderRight.Read, FolderRight.ReadDrafts],
        FolderRight.Delete => [FolderRight.See, FolderRight.Read],
        FolderRight.Print => [FolderRight.See],
        FolderRight.Manage => [FolderRight.See, FolderRight.Read, FolderRight.ReadDrafts],
        _ => throw new ArgumentOutOfRangeException(nameof(right)),
    };

    /// <summary>Was ein Druckerrecht einschließt.</summary>
    public static IReadOnlyList<PrinterRight> Implied(PrinterRight right) => right switch
    {
        PrinterRight.See => [],
        PrinterRight.Print or PrinterRight.Jobs or PrinterRight.Control => [PrinterRight.See],
        PrinterRight.Manage => [PrinterRight.See, PrinterRight.Control],
        _ => throw new ArgumentOutOfRangeException(nameof(right)),
    };

    internal static int Bit(FolderRight right) => 1 << (int)right;

    internal static int Bit(PrinterRight right) => 1 << (int)right;

    internal static int Mask(IEnumerable<FolderRight> rights) => rights.Aggregate(0, (mask, r) => mask | Bit(r) | Implied(r).Aggregate(0, (m, i) => m | Bit(i)));

    internal static int Mask(IEnumerable<PrinterRight> rights) => rights.Aggregate(0, (mask, r) => mask | Bit(r) | Implied(r).Aggregate(0, (m, i) => m | Bit(i)));

    internal static IReadOnlyList<FolderRight> FolderRights(int mask) => [.. Enum.GetValues<FolderRight>().Where(r => (mask & Bit(r)) != 0)];

    internal static IReadOnlyList<PrinterRight> PrinterRights(int mask) => [.. Enum.GetValues<PrinterRight>().Where(r => (mask & Bit(r)) != 0)];

    internal static int AllFolderRights { get; } = Mask(Enum.GetValues<FolderRight>());

    internal static int AllPrinterRights { get; } = Mask(Enum.GetValues<PrinterRight>());
}
