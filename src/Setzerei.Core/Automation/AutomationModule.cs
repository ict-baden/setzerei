// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;

namespace Setzerei.Core.Automation;

/// <summary>Modul <c>automation</c>: Drucken ohne Bedienung aus Ordnern, HTTP, TCP, Datenbanken, Zeitplänen und Postfächern.</summary>
public sealed class AutomationModule : IModule
{
    /// <inheritdoc/>
    public string Name => "automation";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, SetzereiOptions options)
    {
        services.TryAddSingleton(new EngineTimes());
        services.AddSingleton<RunStore>();
        services.AddSingleton<InputFiles>();
        services.AddSingleton<ActiveStore>();
        services.AddSingleton<Planner>();
        services.AddSingleton<Runner>();
        services.AddSingleton<Replier>();
        services.AddSingleton<RunSignals>();
        services.AddSingleton<Answers>();
        services.AddSingleton<SourceHost>();
        services.AddSingleton<AutomationService>();
        services.AddSingleton<IWebhookUse, AutomationWebhookUse>();
        services.AddSingleton<IUsageSource, AutomationUsage>();
        services.AddSingleton<RunService>();
        services.AddSingleton<PreviewService>();
        services.AddSingleton<InboundService>();
        services.AddSingleton<AutomationEngine>();
        services.AddHostedService(sp => sp.GetRequiredService<AutomationEngine>());
        services.AddSingleton<IPrintJobObserver, AutomationPrintObserver>();

        services.AddStartupStep<ReleaseOldSources>();
        services.AddRestoreCleanup<AutomationRestoreCleanup>();
        services.AddScheduledTask<AutomationCleanupTask>();
        services.AddNoticeSource<AutomationNotices>();
        services.AddMetricSource<AutomationMetrics>();
        services.AddEventTopic(AutomationTopics.Automations, Permissions.AutomationView);
        services.AddContentReference("automation_automations", "sample_sha256");
        services.AddContentReference("automation_runs", "input_sha256");
        services.AddContentReference("automation_runs", "plan_sha256");
        services.AddSecretColumn("automation_automations", "draft_password");
        services.AddSecretColumn("automation_automations", "active_password");

        services.AddSettings(new SettingsSection<AutomationAccessSettings>("automation.access", Permissions.OperationsSettings)
            .List(s => s.Folders, 50, f => ServerFolders.IsRoot(f) ? null : "automation.folderInvalid")
            .List(s => s.MailServers, 50, e => MailServers.IsValid(e) ? null : "automation.mailServerInvalid")
            .Text(s => s.TcpAddress, required: true, max: 64)
            .Integer(s => s.TcpFrom, 1024, 65535)
            .Integer(s => s.TcpTo, 1024, 65535)
            .Validate((s, v) =>
            {
                if (!IPAddress.TryParse(s.TcpAddress, out _)) v.Add("tcpAddress", "automation.addressInvalid");
                if (s.TcpTo < s.TcpFrom) v.Add("tcpTo", "automation.portsReversed");
            }));
        services.AddSettings(new SettingsSection<AutomationRunSettings>("automation.runs", Permissions.OperationsSettings)
            .Integer(s => s.Parallel, 1, 32)
            .Integer(s => s.MaxInputMegabytes, 1, 100, "megabytes")
            .Integer(s => s.KeepInputDays, 1, 3650, "days")
            .Integer(s => s.KeepDays, 1, 3650, "days")
            .Validate((s, v) =>
            {
                if (s.KeepInputDays > s.KeepDays) v.Add("keepInputDays", "automation.longerThanRuns");
            }));
    }
}
