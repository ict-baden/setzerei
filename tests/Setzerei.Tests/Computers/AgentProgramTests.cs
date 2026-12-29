// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Setzerei.Agent;
using Setzerei.Core;
using Setzerei.Core.Computers;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Operations;
using Setzerei.Core.Printers;
using Setzerei.Core.Printing;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Tests.Computers;

/// <summary>Das Programm selbst: Dateien, Freigaben, Befehle und die Verbindung über HTTPS.</summary>
public sealed class AgentProgramTests
{
    [Fact]
    public void The_journal_remembers_what_may_have_been_sent()
    {
        using var temp = new TempFolder();
        var folder = new DataFolder(temp.Path);
        var time = new ShiftedTime();
        var (journal, pending) = SendJournal.Open(folder, "PC", time, Guid.NewGuid().ToString("N"));
        Assert.Empty(pending);
        journal.Sending("a", time.GetUtcNow());
        journal.Sending("b", time.GetUtcNow());
        journal.Finished(new AgentResult { Id = "b", State = AgentStates.Done, Started = true });
        journal.Sending("c", time.GetUtcNow());
        journal.Finished(new AgentResult { Id = "c", State = AgentStates.Done, Started = true });
        journal.Accepted("c");
        var epoch = journal.Epoch;
        journal.Dispose();
        File.AppendAllText(folder.Path(AgentFiles.JournalFile), "{\"sending\":\"halb"); // Stromausfall mitten im Schreiben

        (journal, pending) = SendJournal.Open(folder, "PC", time, Guid.NewGuid().ToString("N"));
        Assert.True(journal.Epoch > epoch);
        Assert.Equal([("a", AgentStates.Failed, true, PrintingErrors.ComputerLost.Code), ("b", AgentStates.Done, true, null)], pending.OrderBy(p => p.Id).Select(p => (p.Id, p.State, p.Started, p.Error?.Code)));
        journal.Accepted("a");
        for (var i = 0; i < 6000; i++)
        {
            journal.Finished(new AgentResult { Id = $"x{i}", State = AgentStates.Done, Started = true });
            journal.Accepted($"x{i}");
            if (i == 20) time.Advance(-TimeSpan.FromDays(30)); // eine falsch gestellte Uhr darf die Zahl der Starts nicht senken
        }
        epoch = journal.Epoch;
        journal.Dispose();
        Assert.True(new FileInfo(folder.Path(AgentFiles.JournalFile)).Length < 1200 * 1024); // wächst nicht ohne Ende
        (journal, pending) = SendJournal.Open(folder, "PC", time, Guid.NewGuid().ToString("N"));
        Assert.Equal(epoch + 1, journal.Epoch);
        Assert.Equal("b", Assert.Single(pending).Id);
        journal.Dispose();
    }

    [Theory]
    [InlineData("Etiketten Tor 1", "USB001", true)]
    [InlineData("etiketten tor 1", "USB001", true)]
    [InlineData("Chefbüro", "IP_10.0.0.4", false)]
    [InlineData("Als PDF", "PORTPROMPT:", false)] // fragte am Bildschirm nach einer Datei
    [InlineData("Umgeleitet", "TS003", false)]
    [InlineData("Datei", "FILE:", true)] // ausdrücklich genannt
    public void Wildcards_never_release_queues_without_a_device(string name, string port, bool allowed) =>
        Assert.Equal(allowed, LocalPrinters.Allows(new AgentPolicy { Printers = ["*", "Datei"], Blocked = ["Chef*"] }, new AgentQueue { Name = name, Port = port }));

    [Fact]
    public void Commands_change_the_releases()
    {
        var policy = new AgentPolicy();
        void Released(string[] printers, string[] blocked)
        {
            Assert.Equal(printers, policy.Printers);
            Assert.Equal(blocked, policy.Blocked);
        }
        policy = AgentCommandLine.ChangePrinters(policy, "block", ["Chef*"]);
        Released(["*"], ["Chef*"]);
        policy = AgentCommandLine.ChangePrinters(policy, "allow", ["chef*"]);
        Released(["*", "chef*"], []);
        policy = AgentCommandLine.ChangePrinters(policy, "only", ["Tor 1"]);
        Released(["Tor 1"], []);
        Assert.Equal("ipp://drucker.example/ipp", LocalPrinters.Harmless("ipp://name:geheim@drucker.example/ipp"));
        Assert.Equal("USB001", LocalPrinters.Harmless("USB001"));
    }

    [Fact]
    public void The_wrong_build_says_which_package_is_the_right_one()
    {
        Assert.Contains("setzerei-agent-win-x64", AgentPlatform.Missing(windows: true));
        Assert.DoesNotContain("windows", AgentPlatform.Missing(windows: false), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("http://setzerei.example", null, false, false)] // Schlüssel und Druckdaten offen im Netz
    [InlineData("http://setzerei.example", null, true, true)]
    [InlineData("http://127.0.0.1:9320/", null, false, true)]
    [InlineData("setzerei.example:9443", null, false, true)]
    [InlineData("https://setzerei.example/druck", null, false, true)]
    [InlineData("https://name:wort@setzerei.example", null, false, false)]
    [InlineData("ftp://setzerei.example", null, false, false)]
    [InlineData("https://setzerei.example", "12:34", false, false)]
    public void Server_addresses_are_checked(string server, string? fingerprint, bool allowHttp, bool valid)
    {
        if (valid) Assert.DoesNotContain("//", AgentConnection.Create(server, fingerprint, allowHttp, null).Server.Split("://")[1]);
        else Assert.Throws<ConfigurationException>(() => AgentConnection.Create(server, fingerprint, allowHttp, null));
    }

    [Fact]
    public void The_key_is_stored_protected()
    {
        using var temp = new TempFolder();
        var files = new AgentFiles(new DataFolder(temp.Path));
        files.Save(new AgentConnection { Server = "https://setzerei.example", ComputerId = "1", Computer = "PC", Key = KeyProtection.Protect("setc_geheim") });
        Assert.Equal("setc_geheim", KeyProtection.Unprotect(files.Connection()!.Key));
        if (OperatingSystem.IsWindows()) Assert.DoesNotContain("setc_geheim", File.ReadAllText(temp.File(AgentFiles.ConnectionFile)));
        else Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(temp.File(AgentFiles.ConnectionFile)));
    }

    [Fact]
    public void The_status_names_the_reason()
    {
        var status = new AgentStatus { Name = "Tor-PC", Connected = true, SeenAt = new DateTimeOffset(2026, 3, 4, 5, 6, 0, TimeSpan.Zero) };
        (string Text, bool Connected) Describe(AgentStatus s, bool running = true) => AgentCommandLine.Describe(s, running, "/logs", TimeZoneInfo.Utc);
        Assert.Equal(("Verbunden.", true), Describe(status));
        var warned = Describe(status with { RefusedAt = status.SeenAt });
        Assert.True(warned.Connected);
        Assert.Contains("zweiter Rechner", warned.Text);
        void Fails(string part, AgentStatus s, bool running = true)
        {
            var (text, connected) = Describe(s, running);
            Assert.False(connected);
            Assert.Contains(part, text);
        }
        Fails("Ein anderer Rechner (KLON, 198.51.100.7)", status with { Elsewhere = true, Other = "KLON, 198.51.100.7" });
        Fails("läuft nicht", status with { Connected = false }, running: false);
        Fails("zuletzt 04.03.2026 05:06", status with { Connected = false });
        Fails("/logs", status with { Connected = false });
    }

    [Fact]
    public void The_service_runs_without_special_rights()
    {
        var create = AgentCommandLine.Service.WindowsCommands(@"C:\Program Files\Setzerei Agent\setzerei-agent.exe", @"D:\Meine Daten")[0];
        Assert.Contains(@"""C:\Program Files\Setzerei Agent\setzerei-agent.exe"" run --data ""D:\Meine Daten""", create);
        Assert.Contains(@"NT SERVICE\SetzereiAgent", create);
        var packaged = File.ReadAllLines(Path.Combine(Root, "packaging", "ictbaden-setzerei-agent.service"));
        static string[] Lines(IEnumerable<string> unit) => [.. unit.Where(l => l.Length > 0 && !l.StartsWith('#') && !l.StartsWith("ExecStart=", StringComparison.Ordinal))];
        Assert.Equal(Lines(AgentCommandLine.Service.UnitText("/opt/ictbaden/setzerei-agent/setzerei-agent", AgentInfo.DefaultFolder, null).Split('\n')), Lines(packaged));
        Assert.Contains("ExecStart=/opt/ictbaden/setzerei-agent/setzerei-agent run --data /var/lib/ictbaden/setzerei-agent", packaged);
    }

    /// <summary>Echter Server, echtes Programm, echte Leitung: anmelden, drucken, hart beenden, neu starten.</summary>
    [Fact]
    public async Task The_program_connects_over_https_and_prints()
    {
        using var folder = new TempFolder();
        using var data = new TempFolder();
        var pfx = CertificateHolder.CreateSelfSigned(["localhost"], DateTimeOffset.UtcNow, 30);
        await File.WriteAllBytesAsync(folder.File("server.pfx"), pfx);
        var fingerprint = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(pfx, null).GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var options = new SetzereiOptions { DataFolder = folder.Path, Urls = ["https://127.0.0.1:0"], Https = new HttpsOptions { Certificate = "server.pfx" }, PasswordIterations = 1000, Setup = new SetupOptions { AdminUser = "admin", AdminPassword = "Nur-fuer-diesen-Test-7" }, Log = new LogOptions { File = false, Level = "error" } };
        await using var app = ServerHost.Build(options);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var system = new Access(Actor.System(), EffectiveRights.None, system: true);
        var computers = app.Services.GetRequiredService<ComputerService>();
        var computer = await computers.CreateAsync(system, new ComputerInput { Name = "Außenlager" });
        // Der Verwalter bekommt zum Code, was der Befehl am Computer braucht: Adresse und Fingerabdruck des selbst signierten Zertifikats.
        using var browser = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true }) { BaseAddress = new Uri(address + "/api/v1/") };
        browser.DefaultRequestHeaders.Add("X-Setzerei", "1");
        browser.DefaultRequestHeaders.Add("Origin", address);
        (await browser.PostAsJsonAsync("session", new { userName = "admin", password = "Nur-fuer-diesen-Test-7" })).EnsureSuccessStatusCode();
        (await browser.PutAsJsonAsync("me/password", new { currentPassword = "Nur-fuer-diesen-Test-7", newPassword = "Danach-gilt-dieses-8" })).EnsureSuccessStatusCode();
        var made = await (await browser.PostAsJsonAsync($"computers/{computer.Id}/code", new { })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>();
        Assert.Equal((address, fingerprint), ((string)made!["server"]!, (string)made["fingerprint"]!));
        var code = (string)made["code"]!;

        string[] Data(params string[] args) => [.. args, "--data", data.Path];
        var refused = await RunAsync(1, Data("connect", "--server", address, "--code", code));
        Assert.Contains(fingerprint, refused.Error.Replace(":", "", StringComparison.Ordinal)); // dem Zertifikat traut der Rechner nicht; der Code ist nicht verbraucht
        await using var device = PrinterSimulator.Start();
        Assert.Contains("Außenlager", (await RunAsync(0, Data("connect", "--server", address, "--code", code, "--fingerprint", fingerprint, "--networks", "127.0.0.1"))).Output);
        var idle = (await RunAsync(1, Data("status"))).Output;
        Assert.Contains("Außenlager", idle);
        Assert.Contains("Der Agent läuft nicht", idle);
        Assert.DoesNotContain("Achtung", idle); // ein Server für die Produktion braucht keinen Hinweis
        await app.Services.GetRequiredService<Db>().WriteAsync(tx => app.Services.GetRequiredService<ISettings>().UpdateAsync<GeneralSettings>(tx, Actor.System(), s => s with { EnvironmentKind = EnvironmentKind.Test, EnvironmentName = "Probelauf" }));
        idle = (await RunAsync(1, Data("status"))).Output;
        Assert.Contains("Probelauf", idle);
        Assert.DoesNotContain("unknown system", idle);
        Assert.Contains(device.Address.Split(':')[1], (await RunAsync(0, Data("networks", "allow", "--ports", device.Address.Split(':')[1]))).Output);
        await RunAsync(0, Data("printers", "only", "gibt es nicht"));
        await RunAsync(2, "unsinn");
        Assert.Contains("connect", (await RunAsync(0)).Output);
        Assert.NotEmpty((await RunAsync(0, "--version")).Output);

        var running = Run(Data("run"));
        try
        {
            await AgentBench.UntilAsync(async () => (await computers.GetAsync(system, computer.Id)) is { State: ComputerState.Connected, Networks.Count: 1 }, "verbunden");
            await RunAsync(1, Data("run")); // ein zweiter mit demselben Ordner
            Assert.Contains("Verbunden.", (await RunAsync(0, Data("status"))).Output);
            var printer = await app.Services.GetRequiredService<PrinterService>().CreateAsync(system, new PrinterInput { Name = "Tor", Address = device.Address, Connection = PrinterConnection.Network, ComputerId = computer.Id });
            var service = app.Services.GetRequiredService<IPrintService>();
            async Task PrintAsync(int jobs)
            {
                var job = await service.SubmitRawAsync(system, new RawPrintRequest { Printer = printer.Id, Data = "^XA^FDHallo^FS^XZ"u8.ToArray(), JobName = "Probe", Source = PrintSource.Api });
                await AgentBench.UntilAsync(async () => (await service.GetAsync(system, job.Id)).State == PrintJobState.Printed, "gedruckt");
                Assert.Equal(jobs, device.Jobs.Count);
            }
            await PrintAsync(1);
            running.Kill();
            await running.WaitForExitAsync();
            running.Dispose();
            running = Run(Data("run"));
            await PrintAsync(2);

            // Entfernt der Verwalter den Computer aus der Setzerei, hört der Agent auf zu arbeiten und sagt, warum.
            await computers.UpdateAsync(system, computer.Id, new ComputerInput { Blocked = true }, (await computers.GetAsync(system, computer.Id)).Version);
            await AgentBench.UntilAsync(() => Task.FromResult(Directory.EnumerateFiles(Path.Combine(data.Path, "logs")).Any(f => File.ReadAllTextShared(f).Contains("in der Setzerei gesperrt", StringComparison.Ordinal))), "Grund im Protokoll");
            Assert.Contains("in der Setzerei gesperrt", (await RunAsync(1, Data("status"))).Error);
        }
        finally
        {
            if (!running.HasExited) running.Kill();
            running.Dispose();
        }
        await app.StopAsync();
    }

    /// <summary>
    /// Das Programm aus seinem eigenen Ausgabeordner: Neben den Tests fehlen ihm Bibliotheken, die dort aus ASP.NET Core kommen.
    /// <c>SETZEREI_TEST_AGENT</c> nennt stattdessen die Programmdatei eines fertigen Pakets.
    /// </summary>
    private static string Program
    {
        get
        {
            if (Packaged is { } file) return file;
            var tests = new DirectoryInfo(AppContext.BaseDirectory);
            return Path.Combine(Root, "src", "Setzerei.Agent", "bin", tests.Parent!.Name, tests.Name, "setzerei-agent.dll");
        }
    }

    private static string? Packaged => Environment.GetEnvironmentVariable("SETZEREI_TEST_AGENT") is { Length: > 0 } file ? Path.GetFullPath(file, Root) : null;

    private static string Root
    {
        get
        {
            var folder = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(folder, "Setzerei.slnx"))) folder = Path.GetDirectoryName(folder.TrimEnd(Path.DirectorySeparatorChar))!;
            return folder;
        }
    }

    private static async Task<(string Output, string Error)> RunAsync(int exitCode, params string[] arguments)
    {
        using var process = Start(arguments);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw;
        }
        var result = (await output, await error);
        Assert.True(process.ExitCode == exitCode, $"{string.Join(' ', arguments)}: Rückgabe {process.ExitCode} statt {exitCode}\n{result.Item1}\n{result.Item2}");
        return result;
    }

    private static Process Start(params string[] arguments)
    {
        var start = new ProcessStartInfo(Packaged ?? "dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, UseShellExecute = false };
        if (Packaged is null) start.ArgumentList.Add(Program);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    /// <summary>Lässt den Agenten laufen; seine Ausgabe liest niemand, sie darf ihn aber nicht aufhalten.</summary>
    private static Process Run(params string[] arguments)
    {
        var process = Start(arguments);
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }
}
