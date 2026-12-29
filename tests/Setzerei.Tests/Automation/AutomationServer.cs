// SPDX-License-Identifier: MIT
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Security;
using Setzerei.Tests.Library;
using Setzerei.Tests.Printing;

namespace Setzerei.Tests.Automation;

/// <summary>Server mit allen echten Modulen, einem simulierten Drucker, der Vorlage „Test/Artikel“ und einem eingetragenen Ordner.</summary>
internal sealed partial class AutomationServer : IAsyncDisposable
{
    public static readonly EngineTimes FastTimes = new() { Poll = TimeSpan.FromMilliseconds(100), FirstPause = TimeSpan.FromMilliseconds(100), MaxPause = TimeSpan.FromMilliseconds(400), Mail = TimeSpan.FromSeconds(3) };

    private readonly List<PrinterSimulator> _devices = [];

    private readonly Action<IServiceCollection>? _services;

    private AutomationServer(SetzereiFixture server, Action<IServiceCollection>? services) => (Server, _services) = (server, services);

    public SetzereiFixture Server { get; }

    public TestClient Admin { get; private set; } = null!;

    public PrinterSimulator Device => _devices[0];

    /// <summary>Eingetragener Ordner für Eingaben und Rückmeldungen.</summary>
    public string Root { get; private set; } = "";

    public string In => Path.Combine(Root, "in");

    public AutomationEngine Engine => Server.Get<AutomationEngine>();

    public static Action<IServiceCollection> Register(Action<IServiceCollection>? services = null) => s =>
    {
        s.AddSingleton(PrintServer.FastTimes);
        s.AddSingleton(FastTimes);
        services?.Invoke(s);
    };

    public static async Task<AutomationServer> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite, Action<IServiceCollection>? services = null)
    {
        var result = new AutomationServer(await SetzereiFixture.StartAsync(kind, null, Register(services)), services);
        await result.AddPrinterAsync("Versand 1");
        await result.Server.PutAsync("Test/Artikel.plakette", Samples.Bytes(StubTemplates.Simple()));
        result.Admin = await result.Server.SignInAsync();
        result.Root = Directory.CreateDirectory(Path.Combine(result.Server.Options.DataFolder, "eingang")).FullName;
        Directory.CreateDirectory(result.In);
        await result.AccessAsync();
        return result;
    }

    /// <summary>Gibt den Eingangsordner, die Ports und diese Mailserver frei.</summary>
    public Task AccessAsync(params string[] mailServers) => SettingsAsync("automation.access", new { folders = new[] { Root }, mailServers, tcpAddress = "127.0.0.1", tcpFrom = 1024, tcpTo = 65535 });

    /// <summary>Automatik an einem Postfach; der Mailserver ist freigegeben.</summary>
    public async Task<AutomationDefinition> MailAsync(FakeImap mail, MailSource source)
    {
        await AccessAsync($"127.0.0.1:{mail.Port}");
        return Folder() with { Source = new SourceDefinition { Kind = SourceKind.Mail, Mail = source with { Host = "127.0.0.1", Port = mail.Port, Security = MailSecurity.None, UserName = "etiketten", PollSeconds = 10 } } };
    }

    /// <summary>Beendet den Server und startet ihn auf denselben Daten neu; der Drucker bleibt.</summary>
    public async Task RestartAsync()
    {
        await Server.RestartAsync(null, Register(_services));
        await SignInAgainAsync();
    }

    /// <summary>Startet erst nach dieser Zeit wieder; die Tabellen im Speicher sind danach neu.</summary>
    public async Task RestartLaterAsync(TimeSpan time, Action<FakeTables> fill)
    {
        await Server.StopAsync();
        Server.Time.Advance(time);
        await Server.RestartAsync(null, s =>
        {
            Register(_services)(s);
            s.AddSingleton(sp =>
            {
                var tables = new FakeTables(sp);
                fill(tables);
                return tables;
            });
        });
        await SignInAgainAsync();
    }

    /// <summary>Neue Anmeldung, wenn die alte durch die vorgestellte Uhr abgelaufen ist.</summary>
    public async Task SignInAgainAsync() => Admin = await Server.SignInAsync();

    /// <summary>Konto mit einer mitgelieferten Rolle.</summary>
    public async Task<UserDetail> UserAsync(string name, string role) => await Server.Get<UserService>().CreateAsync(Server.System,
        new UserCreate { UserName = name, DisplayName = $"Name {name}", Password = SetzereiFixture.Password, PasswordChangeRequired = false, RoleIds = [await Server.BuiltInRoleAsync(role)] });

    /// <summary>Server, dessen Datenverbindungen auf Tabellen im Speicher zeigen.</summary>
    public static Task<AutomationServer> StartWithTablesAsync(DatabaseKind kind) => StartAsync(kind, s =>
    {
        s.AddSingleton<FakeTables>();
        s.AddSingleton<Setzerei.Core.Variables.IDataConnections>(sp => sp.GetRequiredService<FakeTables>());
    });

    public FakeTables Tables => Server.Get<FakeTables>();

    /// <summary>Eingetragene Datenverbindung mit Schreibrecht.</summary>
    public async Task<string> ConnectionAsync(string name = "ERP", bool allowWrites = true) => (string)(await Admin.PostAsync("/connections", new
    {
        name, kind = "postgreSql", allowWrites, targets = new[] { new { server = "127.0.0.1", port = 1, database = "erp", authentication = "none", userName = "erp" } },
    }).Ok())["id"]!;

    /// <summary>Ein freier Port.</summary>
    public static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public async Task SettingsAsync(string key, object value)
    {
        var current = await Admin.GetAsync($"/settings/{key}").Ok();
        await Admin.PutAsync($"/settings/{key}", new { version = (int)current["version"]!, value }).Ok();
    }

    public async Task<PrinterSimulator> AddPrinterAsync(string name)
    {
        var device = PrinterSimulator.Start(name);
        _devices.Add(device);
        await Server.Get<PrinterService>().CreateAsync(Server.System, new PrinterInput { Name = name, Connection = PrinterConnection.Network, Address = new Optional<string?>(device.Address, true), Language = PrinterLanguage.Zpl, Dpi = 203 });
        return device;
    }

    /// <summary>Ein Druck der Testvorlage: Feld <c>Artikel</c> gleichnamig, Menge aus <c>Menge</c>, wenn verlangt.</summary>
    public static PrintStep Step(string? quantity = null, string template = "Test/Artikel", string? printer = "Versand 1") => new()
    {
        Template = new ValueRule { Source = template }, Printer = printer is null ? null : new ValueRule { Source = printer }, Quantity = quantity is null ? null : new ValueRule { Kind = ValueKind.Field, Source = quantity },
    };

    public AutomationDefinition Folder(Func<FolderSource, FolderSource>? change = null) => new()
    {
        Source = new SourceDefinition { Kind = SourceKind.Folder, Folder = (change ?? (f => f))(new FolderSource { Root = Root, Path = "in", Pattern = "*.csv", SettleSeconds = 0, PollSeconds = 1 }) },
        Steps = [Step("Menge")], RunAs = new RunAsAccount(PrincipalKind.User, Server.AdminId),
    };

    public AutomationDefinition Http(AnswerTime answer = AnswerTime.Accepted) => new()
    {
        Source = new SourceDefinition { Kind = SourceKind.Http, Http = new HttpSource() }, Format = new FormatDefinition { Kind = InputFormat.Json }, Steps = [Step()],
        RunAs = new RunAsAccount(PrincipalKind.User, Server.AdminId), Reply = new ReplyDefinition { Answer = answer, TimeoutSeconds = 20 },
    };

    /// <summary>Legt an, aktiviert und startet; liefert Kennung und bei HTTP den Schlüssel.</summary>
    public async Task<(string Id, string? Key)> ActivateAsync(AutomationDefinition definition, string name = "Test", bool trial = false, string? password = null)
    {
        var created = await Admin.PostAsync("/automations", password is null ? new { name, definition } : (object)new { name, definition, password }).Ok(HttpStatusCode.Created);
        var id = (string)created["id"]!;
        string? key = null;
        if (definition.Source.Kind == SourceKind.Http) key = (string)(await Admin.PostAsync($"/automations/{id}/key").Ok())["key"]!;
        var version = (int)(await Admin.GetAsync($"/automations/{id}").Ok())["version"]!;
        await Admin.PostAsync($"/automations/{id}/activate", new { version, trial }).Ok();
        return (id, key);
    }

    /// <summary>Schickt eine Eingabe an den HTTP-Eingang.</summary>
    public Task<Answer> SendAsync((string Id, string? Key) automation, string body, string query = "", string? idempotencyKey = null, string? address = null, SetzereiFixture? node = null)
    {
        var client = (node ?? Server).Anonymous(address);
        client.Bearer = automation.Key;
        (string, string)[] headers = idempotencyKey is null ? [] : [("Idempotency-Key", idempotencyKey)];
        return client.PostAsync($"/inputs/{automation.Id}{query}", new ByteArrayContent(Encoding.UTF8.GetBytes(body)), headers);
    }

    /// <summary>Legt eine Datei so ab, wie es ein anderes Programm tut.</summary>
    public void Drop(string name, string content) => Drop("in", name, content);

    /// <summary>
    /// Legt eine fertige Datei in einen Eingangsordner. Ohne Wartezeit nähme die Automatik eine Datei auch halb geschrieben; unter Linux hält sie
    /// davon keine Sperre ab. Darum entsteht sie daneben und wird umbenannt.
    /// </summary>
    public void Drop(string folder, string name, string content)
    {
        var whole = Path.Combine(Server.Options.DataFolder, Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(whole, content, new UTF8Encoding(false));
        File.Move(whole, Path.Combine(Root, folder, name), overwrite: true);
    }

    /// <summary>Wartet, bis so viele Ausführungen abgeschlossen sind; älteste zuerst.</summary>
    public async Task<IReadOnlyList<JsonNode>> RunsAsync(string automationId, int count = 1, int seconds = 30)
    {
        IReadOnlyList<JsonNode> runs = [];
        for (var i = 0; i < seconds * 20; i++)
        {
            runs = [.. (await Admin.GetAsync($"/automation-runs?filter.automation={automationId}&sort=receivedAt&limit=500").Ok())["items"]!.AsArray().Select(r => r!)];
            if (runs.Count(r => (string)r["state"]! is not ("queued" or "running" or "printing")) >= count) return runs;
            await Task.Delay(50);
        }
        throw new Xunit.Sdk.XunitException($"Erwartet {count} Ausführungen, da sind: {string.Join("; ", runs.Select(r => r.ToJsonString()))} – {(await Admin.GetAsync($"/automations/{automationId}")).Text}");
    }

    /// <summary>Wartet, bis eine Bedingung gilt.</summary>
    public static async Task UntilAsync(Func<Task<bool>> condition, string what, int seconds = 20)
    {
        for (var i = 0; i < seconds * 40; i++)
        {
            if (await condition()) return;
            await Task.Delay(25);
        }
        throw new Xunit.Sdk.XunitException($"Nicht eingetreten: {what}");
    }

    public static Task UntilAsync(Func<bool> condition, string what, int seconds = 20) => UntilAsync(() => Task.FromResult(condition()), what, seconds);

    /// <summary>Artikelnummern in der Reihenfolge des Drucks, je Etikett eine.</summary>
    public static IReadOnlyList<string> Articles(PrinterSimulator device) => [.. device.Jobs.SelectMany(j => ArticleText().Matches(j.Text).Select(m => m.Groups[1].Value))];

    public async Task<JsonNode> DetailAsync(string id) => (await Admin.GetAsync($"/automations/{id}").Ok()).Json;

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        foreach (var device in _devices) await device.DisposeAsync();
    }

    [GeneratedRegex(@"Artikel (\d+)")]
    private static partial Regex ArticleText();
}
