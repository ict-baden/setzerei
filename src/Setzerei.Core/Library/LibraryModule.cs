// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Core.Data;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Library;

/// <summary>Modul <c>library</c>: Ablage der Vorlagen mit Ordnern, Revisionen, Papierkorb, Suche und Vorschau.</summary>
public sealed class LibraryModule : IModule
{
    /// <inheritdoc/>
    public string Name => "library";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.AddSingleton<LibraryTrees>();
        services.AddSingleton<IHierarchySource>(sp => sp.GetRequiredService<LibraryTrees>());
        services.AddSingleton<LibraryAssets>();
        services.AddSingleton<TemplateGuard>();
        services.AddSingleton<ITemplateGuard>(sp => sp.GetRequiredService<TemplateGuard>());
        services.AddSingleton<ContentIntake>();
        services.AddSingleton<RevisionPublishing>();
        services.AddSingleton<IRevisionPublishing>(sp => sp.GetRequiredService<RevisionPublishing>());
        services.AddSingleton<RevisionWriter>();
        services.AddSingleton<FileReader>();
        services.AddSingleton<FolderService>();
        services.AddSingleton<FileService>();
        services.AddSingleton<TransferService>();
        services.AddSingleton<TrashService>();
        services.AddSingleton<PackService>();
        services.AddSingleton<ReportService>();
        services.AddSingleton<LibraryService>();
        services.AddSingleton<ILibrary>(sp => sp.GetRequiredService<LibraryService>());
        services.AddSingleton<ILibraryContent>(sp => sp.GetRequiredService<LibraryService>());
        services.AddSingleton<ILibraryUsage>(sp => sp.GetRequiredService<LibraryService>());
        services.AddSingleton<UsageService>();
        services.AddSingleton<PreviewRenderer>();
        services.AddSingleton<IPreviewRenderer>(sp => sp.GetRequiredService<PreviewRenderer>());
        services.AddSingleton<IMetricSource>(sp => sp.GetRequiredService<PreviewRenderer>());
        services.AddSingleton<InspectionService>();
        services.AddSingleton<LibraryOverview>();
        services.AddSingleton<DraftCleanup>();
        services.AddSingleton<StorageService>();
        services.AddSingleton<LibraryChangeService>();
        services.AddRestoreCleanup<LibraryRestoreCleanup>();
        services.AddSingleton<LibraryFonts>();
        services.AddHostedService(sp => sp.GetRequiredService<LibraryFonts>());
        services.AddScheduledTask<LibraryCleanupTask>();
        services.AddMetricSource<LibraryMetrics>();
        services.AddNoticeSource<LibraryNotices>();
        services.AddEventTopic(LibraryEvents.Topic);
        services.AddContentReference("library_revisions", "content_sha256");
        services.AddContentReference("library_checkouts", "content_sha256");

        services.AddSettings(new SettingsSection<LibrarySettings>("library.general", Permissions.OperationsSettings)
            .Flag(s => s.Versioning)
            .Choice(s => s.Numbering)
            .Flag(s => s.CommentRequired)
            .Integer(s => s.MaxFileMegabytes, 1, 500, "megabytes")
            .List(s => s.Extensions, 100, e => IsExtension(e) ? null : "library.extensionInvalid")
            .Integer(s => s.TrashDays, 0, 3650, "days")
            .Integer(s => s.KeepDrafts, 0, 10_000)
            .Integer(s => s.DraftDays, 1, 3650, "days"));
        services.AddSettings(new SettingsSection<LibraryFontSettings>("library.fonts", Permissions.OperationsSettings)
            .Text(s => s.Folder, required: false, max: 500)
            .List(s => s.Substitutions, 500, e => LibraryFontSettings.Parse(e) is null ? "library.substitutionInvalid" : null));
    }

    private static bool IsExtension(string text) => text.Length is >= 2 and <= 12 && text[0] == '.' && text.Skip(1).All(char.IsAsciiLetterOrDigit);
}
