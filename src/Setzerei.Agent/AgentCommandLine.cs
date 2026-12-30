// SPDX-License-Identifier: MIT
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Setzerei.Commands;
using Setzerei.Core;
using Setzerei.Core.Computers;
using Setzerei.Core.Data;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Agent;

/// <summary>Befehle des Agenten. Rückgabe 0 = in Ordnung, 1 = gescheitert, 2 = falscher Aufruf.</summary>
internal static class AgentCommandLine
{
    private const string Help = """
        Setzerei Agent – verbindet einen Computer mit der Setzerei, damit sie an seine Drucker und die seines Standorts drucken kann

        Aufruf
          setzerei-agent connect --server <adresse> --code <code>   mit dem Code aus der Setzerei anmelden
                     [--service]                                      danach als Dienst einrichten und starten
                     [--networks <a;b>]                               Netze freigeben, in denen Drucker stehen, z. B. 192.168.10.0/24
                     [--fingerprint <sha256>]                         Zertifikat des Servers, wenn der Rechner ihm nicht von selbst traut
                     [--proxy <adresse>] [--allow-http]
          setzerei-agent run                                        in diesem Fenster laufen lassen, Beenden mit Strg+C
          setzerei-agent status                                     Verbindung und Freigaben anzeigen; Rückgabe 1 und der Grund, wenn dieser
                                                                    Computer nicht verbunden ist
          setzerei-agent printers                                   Warteschlangen dieses Computers und ihre Freigabe
          setzerei-agent printers allow|block|only <name>…          Warteschlangen freigeben oder ausnehmen, * steht für beliebige Zeichen
          setzerei-agent networks                                   freigegebene Netze und Ports
          setzerei-agent networks allow|remove <netz>…              Adressen oder Netze freigeben oder zurücknehmen [--ports 9100;515]
          setzerei-agent server <adresse> [--fingerprint <sha256>]  neue Adresse desselben Servers eintragen
          setzerei-agent service install|uninstall                  Windows-Dienst bzw. systemd-Einheit [--user konto, nur Linux]
          setzerei-agent --version

        Optionen
          --data <ordner>            Datenordner

        Der Agent verbindet sich nur nach außen, zum Server. Was er ansprechen darf, steht hier in agent.json und lässt sich vom Server aus
        nicht ändern. Ein laufender Agent übernimmt Änderungen von selbst.
        """;

    private static readonly string[] Switches = ["version", "help", "allow-http", "service"];

    private static readonly Dictionary<string, string> Valued = new(StringComparer.Ordinal)
    {
        ["data"] = "", ["server"] = "", ["code"] = "", ["fingerprint"] = "", ["proxy"] = "", ["networks"] = "", ["ports"] = "", ["user"] = "",
    };

    /// <summary>Der Agent als Dienst.</summary>
    internal static ServiceSetup Service { get; } = new()
    {
        Name = AgentInfo.ServiceName, Unit = "setzerei-agent", Command = "run", Description = "Setzerei Agent – Drucker dieses Computers für die Setzerei", State = "ictbaden/setzerei-agent", DefaultFolder = AgentInfo.DefaultFolder,
    };

    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            var arguments = Arguments.Parse(args, Switches, Valued);
            if (arguments.Has("help") || args.Length == 0)
            {
                Console.WriteLine(Help);
                return 0;
            }
            if (arguments.Has("version"))
            {
                Console.WriteLine($"Setzerei Agent {AgentInfo.Version}, Protokoll {AgentProtocol.Version}");
                return 0;
            }
            try
            {
                return await RunAsync(arguments);
            }
            finally
            {
                if (arguments.Words is [not "service", ..]) UnixOwner.GiveBack(FolderOf(arguments));
            }
        }
        catch (Exception ex) when (ServiceEvents.Report(AgentInfo.ServiceName, ex, ex is ConfigurationException or LinkException))
        {
            throw; // kommt nie vor: Report vermerkt nur und lässt die Behandlung unten entscheiden
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine($"{ex.Message} Aufruf und Optionen: setzerei-agent --help");
            return 2;
        }
        catch (LinkException ex)
        {
            Console.Error.WriteLine(ex.Message);
            if (ex.Certificate is not null)
            {
                Console.Error.WriteLine($"Es hat den Fingerabdruck {ex.Certificate}. Zeigt der Verwalter des Servers denselben, den Befehl mit --fingerprint {ex.Certificate} wiederholen. Sonst nicht weitermachen: Dann antwortet jemand anders.");
            }
            return 1;
        }
        catch (Exception ex) when (ex is ConfigurationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static Task<int> RunAsync(Arguments args) => args.Words switch
    {
        ["connect"] => ConnectAsync(args),
        ["run"] => ServeAsync(args),
        ["status"] => StatusAsync(args),
        ["printers"] => Task.FromResult(ShowPrinters(args)),
        ["printers", "allow" or "block" or "only", _, ..] => Task.FromResult(ChangePrinters(args, args.Words[1], [.. args.Words.Skip(2)])),
        ["networks"] => Task.FromResult(ShowNetworks(args)),
        ["networks", "allow" or "remove", ..] => Task.FromResult(ChangeNetworks(args, args.Words[1] == "allow", [.. args.Words.Skip(2)])),
        ["server", var server] => ChangeServerAsync(args, server),
        ["service", "install"] => Task.FromResult(InstallService(args)),
        ["service", "uninstall"] => Task.FromResult(Service.Uninstall(args.CheckAllUsed)),
        [] => throw new UsageException("Es fehlt ein Befehl."),
        _ => throw new UsageException($"Den Befehl „{string.Join(' ', args.Words)}“ gibt es nicht."),
    };

    private static string FolderOf(Arguments args) => Path.GetFullPath(args.Value("data") ?? AgentInfo.DefaultFolder);

    /// <summary>Öffnet den Datenordner; ohne <paramref name="create"/> muss es ihn schon geben.</summary>
    private static AgentFiles Open(string folder, bool create = false)
    {
        if (!create && !Directory.Exists(folder)) throw new ConfigurationException($"Unter {folder} ist kein Agent eingerichtet. Zuerst „setzerei-agent connect“ ausführen oder den Ordner mit --data nennen.");
        try
        {
            return new AgentFiles(new DataFolder(folder));
        }
        catch (UnauthorizedAccessException)
        {
            throw new ConfigurationException($"Kein Zugriff auf {folder}. Bitte mit den Rechten eines Verwalters aufrufen{(OperatingSystem.IsWindows() ? " (Eingabeaufforderung „Als Administrator ausführen“)" : " (sudo)")} oder mit --data einen eigenen Ordner nennen.");
        }
    }

    private static async Task<int> ConnectAsync(Arguments args)
    {
        var folder = FolderOf(args);
        var server = args.Value("server") ?? throw new UsageException("Zu connect fehlt --server mit der Adresse der Setzerei.");
        var code = args.Value("code") ?? throw new UsageException("Zu connect fehlt --code mit dem Code aus der Setzerei.");
        var connection = AgentConnection.Create(server, args.Value("fingerprint"), args.Has("allow-http"), args.Value("proxy"));
        var networks = Lists(args.Value("networks"));
        CheckNetworks(networks);
        var service = args.Has("service");
        var user = args.Value("user");
        args.CheckAllUsed();
        if (service && !Environment.IsPrivilegedProcess)
        {
            // Vorher sagen: Der Code gilt nur einmal und wäre sonst verbraucht.
            throw new ConfigurationException($"Zum Einrichten des Dienstes fehlen Rechte. Bitte den Befehl {(OperatingSystem.IsWindows() ? "in einer Eingabeaufforderung mit „Als Administrator ausführen“" : "mit sudo")} wiederholen; der Code ist noch gültig.");
        }
        if (service) ServiceSetup.CheckUser(user);
        var files = Open(folder, create: true);
        var policy = files.Policy();
        files.Save(policy with { Networks = [.. policy.Networks.Union(networks, StringComparer.OrdinalIgnoreCase)] }); // scheitert das Schreiben, dann vor dem Verbrauch des Codes
        AgentEnrolled enrolled;
        using (var link = new ServerLink(connection, null))
        {
            enrolled = await link.EnrollAsync(new AgentEnroll
            {
                Code = code, Machine = Environment.MachineName, System = AgentWorker.SystemName, Version = AgentInfo.Version, ProtocolMin = AgentProtocol.Oldest, ProtocolMax = AgentProtocol.Version,
            }, CancellationToken.None);
        }
        files.Save(connection with { ComputerId = enrolled.ComputerId, Computer = enrolled.Name, Key = KeyProtection.Protect(enrolled.Key) });
        Console.WriteLine($"Verbunden: Dieser Computer heißt in der Setzerei „{enrolled.Name}“.");
        ShowEnvironment(enrolled.Environment);
        ShowPrinters(new LocalPrinters(files));
        if (!service)
        {
            Console.WriteLine("Weiter mit „setzerei-agent run“ zum Ausprobieren in diesem Fenster oder „setzerei-agent service install“ als Dienst. Ein schon laufender Agent verbindet sich von selbst neu.");
            return 0;
        }
        if (!Service.IsInstalled) return Service.Install(folder, user, () => { });
        Console.WriteLine($"Der Dienst „{AgentInfo.ServiceName}“ ist schon eingerichtet und übernimmt die neue Anmeldung von selbst.");
        return 0;
    }

    private static async Task<int> ServeAsync(Arguments args)
    {
        var folder = FolderOf(args);
        args.CheckAllUsed();
        var files = Open(folder, create: true);
        using var gate = FolderLock.TryTake(files.Folder, AgentFiles.LockFile) ?? throw new ConfigurationException($"Mit dem Datenordner {folder} läuft schon ein Agent, vermutlich als Dienst.");
        var level = Enum.TryParse<LogLevel>(files.Policy().LogLevel, ignoreCase: true, out var chosen) ? chosen : throw new ConfigurationException($"{AgentFiles.PolicyFile}: Die Stufe „{files.Policy().LogLevel}“ gibt es nicht (trace, debug, information, warning, error).");
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { ApplicationName = "setzerei-agent" });
        builder.Logging.SetMinimumLevel(level);
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Logging.AddFilter("System", LogLevel.Warning);
        builder.Logging.AddSimpleConsole(console =>
        {
            console.SingleLine = true;
            console.TimestampFormat = "HH:mm:ss ";
            console.ColorBehavior = Console.IsOutputRedirected ? LoggerColorBehavior.Disabled : LoggerColorBehavior.Default;
        });
        builder.Services.AddSingleton<ILoggerProvider>(_ => new FileLogProvider(files.Folder.Logs, retainDays: 30, maxBytes: 20L * 1024 * 1024, TimeProvider.System, "agent-"));
        builder.Services.AddWindowsService(s => s.ServiceName = AgentInfo.ServiceName);
        ServiceEvents.Limit(builder.Logging, AgentInfo.ServiceName);
        builder.Services.AddSystemd();
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(25));
        builder.Services.AddHostedService(sp => new AgentWorker(files, new AgentTimes(), TimeProvider.System, sp.GetRequiredService<ILogger<AgentWorker>>()));
        using var host = builder.Build();
        await host.RunAsync();
        return 0;
    }

    private static async Task<int> StatusAsync(Arguments args)
    {
        var files = Open(FolderOf(args));
        args.CheckAllUsed();
        var running = true;
        using (var gate = FolderLock.TryTake(files.Folder, AgentFiles.LockFile)) running = gate is null;
        Console.WriteLine($"Agent {AgentInfo.Version}, {(running ? "läuft" : "läuft nicht")}, Datenordner {files.Folder.Root}");
        var connection = files.Connection();
        if (connection is null)
        {
            Console.WriteLine("Mit keiner Setzerei verbunden.");
            return 1;
        }
        Console.WriteLine($"Computer „{connection.Computer}“ an {connection.Server}");
        ShowNetworks(files.Policy());
        ShowPrinters(new LocalPrinters(files));
        using var link = new ServerLink(connection, KeyProtection.Unprotect(connection.Key));
        if (await link.StatusAsync(SendJournal.LastBoot(files.Folder), CancellationToken.None) is not { } status)
        {
            Console.WriteLine($"Der Server ist erreichbar (Setzerei {await link.ServerVersionAsync(CancellationToken.None)}), gibt über diesen Computer aber noch keine Auskunft. Dort steht der Zustand unter „Computer“.");
            return running ? 0 : 1;
        }
        var (text, connected) = Describe(status, running, files.Folder.Logs, TimeZoneInfo.Local);
        Console.WriteLine($"Server erreichbar, Setzerei {status.Server}.");
        ShowEnvironment(status.Environment);
        Console.WriteLine(text);
        return connected ? 0 : 1;
    }

    /// <summary>Wer den falschen Server angegeben hat, soll es hier merken und nicht erst am Drucker.</summary>
    private static void ShowEnvironment(string? environment)
    {
        if (!string.IsNullOrWhiteSpace(environment)) Console.WriteLine($"Achtung: Dieser Server dient nicht der Produktion, sein Kennzeichen ist „{environment}“.");
    }

    /// <summary>Sagt, ob dieser Agent verbunden ist, und sonst, warum nicht.</summary>
    internal static (string Text, bool Connected) Describe(AgentStatus status, bool running, string logs, TimeZoneInfo zone)
    {
        string At(DateTimeOffset? at) => at is { } time ? TimeZoneInfo.ConvertTime(time, zone).ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture) : "noch nie";
        if (status.Elsewhere)
        {
            return ($"Nicht verbunden: Ein anderer Rechner ({status.Other}) arbeitet mit demselben Schlüssel, vermutlich eine Kopie dieses Computers oder dieser eine von ihm. Jeder braucht eine eigene Anmeldung: in der Setzerei einen "
                + "weiteren Computer anlegen und den Befehl von dort auf einem der beiden ausführen.", false);
        }
        if (!running) return ($"Nicht verbunden, zuletzt {At(status.SeenAt)}: Der Agent läuft nicht. „setzerei-agent service install“ richtet ihn als Dienst ein, „setzerei-agent run“ startet ihn in diesem Fenster.", false);
        if (!status.Connected) return ($"Nicht verbunden, zuletzt {At(status.SeenAt)}. Der Agent läuft und versucht es weiter; der Grund steht im Protokoll unter {logs}.", false);
        return ("Verbunden." + (status.RefusedAt is null ? "" : $" Am {At(status.RefusedAt)} wollte ein zweiter Rechner mit demselben Schlüssel arbeiten und wurde abgewiesen."), true);
    }

    private static int ShowPrinters(Arguments args)
    {
        var files = Open(FolderOf(args));
        args.CheckAllUsed();
        ShowPrinters(new LocalPrinters(files));
        return 0;
    }

    private static void ShowPrinters(LocalPrinters printers)
    {
        var list = printers.List(out var problem);
        if (list.Count == 0)
        {
            Console.WriteLine(problem ?? "Dieser Computer hat keine Warteschlangen.");
            return;
        }
        Console.WriteLine("Warteschlangen:");
        foreach (var (queue, allowed) in list)
        {
            Console.WriteLine($"  {(allowed ? "frei    " : "gesperrt")}  {queue.Name}{(queue.Driver is null ? "" : $"  ({queue.Driver}{(queue.DriverVersion is null ? "" : " " + queue.DriverVersion)})")}{(!allowed && LocalPrinters.IsVirtual(queue) ? "  – kein Gerät, nur mit genauem Namen freizugeben" : "")}");
        }
    }

    private static int ChangePrinters(Arguments args, string action, IReadOnlyList<string> names)
    {
        var files = Open(FolderOf(args));
        args.CheckAllUsed();
        files.Save(ChangePrinters(files.Policy(), action, names));
        ShowPrinters(new LocalPrinters(files));
        return 0;
    }

    /// <summary>Freigaben nach <c>printers allow|block|only</c>.</summary>
    internal static AgentPolicy ChangePrinters(AgentPolicy policy, string action, IReadOnlyList<string> names)
    {
        IReadOnlyList<string> Without(IReadOnlyList<string> list) => [.. list.Except(names, StringComparer.OrdinalIgnoreCase)];
        return action switch
        {
            "allow" => policy with { Printers = [.. Without(policy.Printers), .. names], Blocked = Without(policy.Blocked) },
            "block" => policy with { Printers = [.. policy.Printers.Where(p => p == "*" || !names.Contains(p, StringComparer.OrdinalIgnoreCase))], Blocked = [.. Without(policy.Blocked), .. names] },
            _ => policy with { Printers = names, Blocked = [] },
        };
    }

    private static int ShowNetworks(Arguments args)
    {
        var files = Open(FolderOf(args));
        args.CheckAllUsed();
        ShowNetworks(files.Policy());
        return 0;
    }

    private static void ShowNetworks(AgentPolicy policy) => Console.WriteLine(policy.Networks.Count == 0
        ? "Netze: keine freigegeben, Netzwerkdrucker spricht dieser Agent nicht an."
        : $"Netze: {string.Join(", ", policy.Networks)} an den Ports {string.Join(", ", policy.Ports)}");

    private static int ChangeNetworks(Arguments args, bool allow, IReadOnlyList<string> networks)
    {
        var files = Open(FolderOf(args));
        var ports = Lists(args.Value("ports")).Select(p => int.TryParse(p, System.Globalization.NumberStyles.None, null, out var port) && port is >= 1 and <= 65535 ? port : throw new ConfigurationException($"„{p}“ ist kein Port.")).ToList();
        args.CheckAllUsed();
        if (networks.Count == 0 && ports.Count == 0) throw new UsageException("Es fehlt das Netz, z. B. 192.168.10.0/24.");
        CheckNetworks(networks);
        var policy = files.Policy();
        policy = policy with { Networks = allow ? [.. policy.Networks.Union(networks, StringComparer.OrdinalIgnoreCase)] : [.. policy.Networks.Except(networks, StringComparer.OrdinalIgnoreCase)] };
        if (ports.Count > 0) policy = policy with { Ports = allow ? [.. policy.Ports.Union(ports)] : [.. policy.Ports.Except(ports)] };
        files.Save(policy);
        ShowNetworks(policy);
        return 0;
    }

    private static async Task<int> ChangeServerAsync(Arguments args, string server)
    {
        var files = Open(FolderOf(args));
        var connection = files.Connection() ?? throw new ConfigurationException("Dieser Computer ist mit keiner Setzerei verbunden. Zuerst „setzerei-agent connect“ ausführen.");
        var changed = AgentConnection.Create(server, args.Value("fingerprint"), args.Has("allow-http") || connection.AllowHttp, args.Value("proxy") ?? connection.Proxy);
        args.CheckAllUsed();
        using var link = new ServerLink(changed, null);
        _ = await link.ServerVersionAsync(CancellationToken.None); // erst eintragen, wenn dort eine Setzerei antwortet
        files.Save(changed with { ComputerId = connection.ComputerId, Computer = connection.Computer, Key = connection.Key });
        Console.WriteLine($"Eingetragen: {changed.Server}. Ein laufender Agent verbindet sich gleich dorthin.");
        return 0;
    }

    private static int InstallService(Arguments args)
    {
        var folder = FolderOf(args);
        var user = args.Value("user");
        args.CheckAllUsed();
        if (Open(folder, create: true).Connection() is null) Console.WriteLine("Hinweis: Dieser Computer ist noch mit keiner Setzerei verbunden. Der Dienst wartet, bis „setzerei-agent connect“ gelaufen ist.");
        return Service.Install(folder, user, () => { });
    }

    private static IReadOnlyList<string> Lists(string? text) => (text ?? "").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void CheckNetworks(IEnumerable<string> networks)
    {
        foreach (var network in networks)
        {
            if (!Networks.IsValid(network)) throw new ConfigurationException($"„{network}“ ist weder Adresse noch Netz, z. B. 192.168.10.0/24.");
        }
    }
}
