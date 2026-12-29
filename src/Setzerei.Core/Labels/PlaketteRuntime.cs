// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Runtime.InteropServices;
using Plakette.Core.Data.Databases;
using Plakette.Core.Export;
using Plakette.Core.Extensibility;
using Plakette.Core.Localization;
using Plakette.Core.Platform;
using Plakette.Core.Printing;
using Plakette.Core.Rendering;
using Plakette.Core.Security;
using Plakette.Core.Settings;
using Plakette.Core.Settings.Secrets;

namespace Setzerei.Core.Labels;

/// <summary>
/// Stellt die prozessweiten Schalter von Plakette auf Serverbetrieb, einmal beim Start und vor dem ersten Etikett: nichts aus dem Profil des
/// Dienstkontos lesen, keine fremden Rechner, keine nachgeladenen Module.
/// </summary>
/// <remarks>
/// Nie <c>ProductionMonitor.Use</c>, <c>PrinterRestrictions.Use</c> oder <c>PathGuard.Confirm</c> aufrufen: Das gilt für alle Benutzer zugleich.
/// Je Auftrag gelten <c>PrintGate.UseSettings(…, local: true)</c> und ein eigenes <c>DataContext</c>.
/// </remarks>
public static class PlaketteRuntime
{
    private static readonly Lock Gate = new();
    private static bool s_done;

    /// <summary>Richtet Plakette ein; weitere Aufrufe tun nichts.</summary>
    public static void Init(DataFolder folder)
    {
        lock (Gate)
        {
            if (s_done) return;
            // Neutrale Vorgaben: Aufträge und Anfragen setzen Sprache und Zahlenformat selbst, nie das Betriebssystem.
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            UiLanguage.Apply(UiLanguage.Fallback);
            PlakettePlatform.Use(OperatingSystem.IsLinux() ? new global::Plakette.Platform.Linux.LinuxPlatform() : new UnsupportedPlatform(RuntimeInformation.OSDescription));
            var secrets = new NoSecrets();
            PlaketteSecrets.Use(secrets);
            DatabaseLogins.Use(new DatabaseLogins(secrets));
            SavedDataSources.Use(new SavedDataSources(null, []));
            PathGuard.Configure(RemoteFileAccess.Deny, []);
            FolderFallback.Active = null;
            FontMap.Use(new FontMapFile());
            PrinterFontStore.Directory = folder.Path("druckerschriften");
            var catalog = new global::Plakette.Core.Extensibility.ModuleCatalog(); // ohne LoadFrom: neben dem Programm liegende Module werden nie geladen
            LabelExport.Register(catalog);
            PlaketteModules.Use(catalog);
            var settings = new PlaketteSettings();
            _ = PrintGate.UseSettings(() => settings);
            s_done = true;
        }
    }

    /// <summary>
    /// Plakette bekommt nie Geheimnisse aus einer gemeinsamen Ablage. Anmeldungen für Datenverbindungen gibt es nur je Vorgang über
    /// <see cref="Variables.IDataConnections"/>.
    /// </summary>
    private sealed class NoSecrets : IModuleSecretStore
    {
        public SecretValue? Get(string moduleId, string key) => null;

        public bool Contains(string moduleId, string key) => false;

        public void Remove(string moduleId, string key)
        {
            // Es gibt nichts zu entfernen.
        }

        public void Set(string moduleId, string key, ReadOnlySpan<char> value) => throw new NotSupportedException("Die Setzerei legt keine Geheimnisse in Plakette ab.");
    }
}
