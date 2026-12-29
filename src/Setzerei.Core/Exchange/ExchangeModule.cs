// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;

namespace Setzerei.Core.Exchange;

/// <summary>Modul <c>exchange</c>: Abgleich mit anderen Servern, Archive der Ablage und Übernahme von Beständen.</summary>
public sealed class ExchangeModule : IModule
{
    /// <inheritdoc/>
    public string Name => "exchange";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.TryAddSingleton(new ExchangeTimes());
        services.TryAddSingleton<FeedTransport>();
        services.AddSingleton<ExchangeSignal>();
        services.AddSingleton<ExchangeInstance>();
        services.AddSingleton<PartnerService>();
        services.AddSingleton<FeedService>();
        services.AddSingleton<FeedClient>();
        services.AddSingleton<SourceService>();
        services.AddSingleton<SyncObjects>();
        services.AddSingleton<SyncPlanner>();
        services.AddSingleton<SyncRunner>();
        services.AddSingleton<SyncService>();
        services.AddSingleton<ImportStage>();
        services.AddSingleton<ImportCheck>();
        services.AddSingleton<ImportService>();
        services.AddSingleton<ImportRunner>();
        services.AddSingleton<ArchiveService>();
        services.AddSingleton<ExchangeWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<ExchangeWorker>());
        services.AddSingleton<ILibraryProtection, SyncProtection>();
        services.AddSingleton<IRevisionUse, SyncRevisionUse>();
        services.AddSingleton<IRevisionUse, OfferedRevisionUse>();
        services.AddSingleton<IUsageSource, ExchangeUsage>();

        services.AddRestoreCleanup<ExchangeRestoreCleanup>();
        services.AddScheduledTask<ExchangeCleanupTask>();
        services.AddEventTopic(ExchangeTopics.Sync, Permissions.OperationsSync);
        services.AddEventTopic(ExchangeTopics.Imports, Permissions.LibraryImport);
        services.AddContentReference("exchange_import_items", "content_sha256");
        services.AddSecretColumn("exchange_sources", "secret");

        services.AddSettings(new SettingsSection<ImportSettings>("exchange.imports", Permissions.OperationsSettings)
            .List(s => s.Folders, 50, f => ServerFolders.IsRoot(f) ? null : "automation.folderInvalid")
            .Integer(s => s.MaxMegabytes, 1, 1_000_000, "megabytes")
            .Integer(s => s.MaxFiles, 1, 1_000_000)
            .Integer(s => s.KeepDays, 1, 3650, "days"));
    }
}
