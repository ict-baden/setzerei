// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Setzerei.Commands;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Security;
using Setzerei.Hosting;

namespace Setzerei.Tests.Hosting;

/// <summary>Befehle der Konsole, mit dem echten Programm in eigenen Prozessen.</summary>
public sealed class CommandLineTests
{
    [Fact]
    public async Task Help_version_and_wrong_calls()
    {
        Assert.Contains("reset-password", (await RunAsync(0, null, "--help")).Output);
        Assert.Contains(ProductInfo.Version, (await RunAsync(0, null, "--version")).Output);
        Assert.Contains("--gibtesnicht", (await RunAsync(2, null, "--gibtesnicht")).Error);
        Assert.Contains("fliegen", (await RunAsync(2, null, "fliegen")).Error);
        using var folder = new TempFolder();
        Assert.Contains("keine Datenbank", (await RunAsync(1, null, "audit", "verify", "--data", folder.Path)).Error);
        Assert.Contains("--days", (await RunAsync(2, null, "audit", "verify", "--data", folder.Path, "--days", "3")).Error);
        Assert.Contains("pg_dump", (await RunAsync(1, null, "backup", "--data", folder.Path, "--database", "postgresql")).Error);
        Assert.Contains("127.0.0.1", (await RunAsync(1, null, "--demo", "--urls", "http://*:0")).Error);
    }

    [Fact]
    public async Task Reset_verify_backup_and_restore()
    {
        await using var server = await SetzereiFixture.StartAsync();
        await server.CreateUserAsync("lena");
        var data = server.Options.DataFolder;

        // im laufenden Betrieb
        Assert.Contains("In Ordnung", (await RunAsync(0, null, "audit", "verify", "--data", data)).Output);
        var output = (await RunAsync(0, null, "admin", "reset-password", "--data", data, "--generate")).Output;
        var password = output.Split('\n').Single(l => l.StartsWith("Kennwort: ", StringComparison.Ordinal))[10..].Trim();
        await server.SignInAsync("admin", password);
        await RunAsync(0, "Von-Der-Konsole-7\n", "admin", "reset-password", "lena", "--data", data);
        await server.SignInAsync("lena", "Von-Der-Konsole-7");
        Assert.Contains("password", (await RunAsync(1, "kurz\n", "admin", "reset-password", "lena", "--data", data)).Error);
        Assert.Contains("admin", (await RunAsync(1, "Von-Der-Konsole-7\n", "admin", "reset-password", "niemand", "--data", data)).Error);
        var file = Path.Combine(data, "sicherung.zip");
        await RunAsync(0, null, "backup", "--output", file, "--data", data);
        Assert.Contains("läuft noch", (await RunAsync(1, null, "restore", file, "--data", data)).Error);
        await server.CreateUserAsync("spaeter");

        await server.StopAsync();
        Assert.Contains("Zurückgespielt", (await RunAsync(0, null, "restore", file, "--data", data)).Output);
        await server.RestartAsync();
        var names = (await server.Get<UserService>().ListAsync(server.System, new ListQuery())).Items.Select(u => u.UserName);
        Assert.Equal(["admin", "lena"], names.Order());
        Assert.Equal(1, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'backup.restored'")));

        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE audit_log SET action = 'x' WHERE number = 2"));
        Assert.Contains("Eintrag 2", (await RunAsync(1, null, "audit", "verify", "--data", data)).Error);
    }

    [Fact]
    public async Task A_certificate_is_created_once()
    {
        using var folder = new TempFolder();
        await RunAsync(0, null, "certificate", "create", "--data", folder.Path, "--name", "druck.example", "--name", "10.0.0.4", "--days", "10");
        Assert.True(File.Exists(folder.File(CertificateHolder.DefaultFile)));
        Assert.Contains("schon ein Zertifikat", (await RunAsync(1, null, "certificate", "create", "--data", folder.Path)).Error);
        Assert.Contains("weder Rechnername", (await RunAsync(1, null, "certificate", "create", "--data", folder.Path, "--name", "a b")).Error);
    }

    [Fact]
    public async Task The_demo_starts_with_the_accounts_it_prints()
    {
        using var folder = new TempFolder();
        using var process = Start("--demo", "--urls", "http://127.0.0.1:0", "--data", folder.Path);
        try
        {
            string? address = null;
            var text = new StringBuilder();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (await process.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                text.AppendLine(line);
                if (line.StartsWith("Demo: ", StringComparison.Ordinal)) address = line.Split(' ')[1];
                if (line.Contains(DemoAccounts.Viewer, StringComparison.Ordinal)) break;
            }
            Assert.NotNull(address);
            Assert.Contains(DemoAccounts.Password, text.ToString());
            using var client = new HttpClient { BaseAddress = new Uri(address!) };
            client.DefaultRequestHeaders.Add("X-Setzerei", "1");
            foreach (var name in new[] { DemoAccounts.Administrator, DemoAccounts.Designer, DemoAccounts.Approver, DemoAccounts.Operator, DemoAccounts.Viewer })
            {
                using var response = await client.PostAsJsonAsync("/api/v1/session", new { userName = name, password = DemoAccounts.Password }, limit.Token);
                response.EnsureSuccessStatusCode();
                Assert.NotEmpty((await response.Content.ReadFromJsonAsync<JsonObject>(limit.Token))!["permissions"]!.AsArray());
            }
            Assert.True((bool)(await client.GetFromJsonAsync<JsonObject>("/api/v1/info", limit.Token))!["demo"]!);
        }
        finally
        {
            process.Kill();
            await process.WaitForExitAsync();
        }
    }

    [Fact]
    public void Generated_passwords_satisfy_every_rule()
    {
        var strict = new PasswordSettings { MinLength = 20, RequireDigit = true, RequireMixedCase = true, RequireSymbol = true };
        for (var i = 0; i < 50; i++)
        {
            var validation = new Validation();
            PasswordRules.Check(validation, "password", CommandLine.GeneratePassword(), "admin", strict);
            Assert.True(validation.Ok);
        }
    }

    [Fact]
    public void Service_definitions_quote_paths()
    {
        var create = CommandLine.Service.WindowsCommands(@"C:\Program Files\Setzerei\setzerei.exe", @"D:\Meine Daten")[0];
        Assert.Contains(@"""C:\Program Files\Setzerei\setzerei.exe"" --data ""D:\Meine Daten""", create);
        Assert.Contains(@"NT SERVICE\Setzerei", create);
        var unit = CommandLine.Service.UnitText("/opt/setzerei/setzerei", "/srv/meine daten", "druck");
        Assert.Contains("ExecStart=/opt/setzerei/setzerei --data \"/srv/meine daten\"\n", unit);
        Assert.Contains("User=druck", unit);
        Assert.Throws<ConfigurationException>(() => CommandLine.Service.UnitText("/opt/setzerei/setzerei", "/srv/daten", null));
        Assert.Contains("DynamicUser=yes", CommandLine.Service.UnitText("/opt/setzerei/setzerei", DataFolder.DefaultPath(), null));
    }

    [Fact]
    public void The_packaged_unit_matches_the_one_of_the_command()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "Setzerei.slnx"))) folder = Path.GetDirectoryName(folder.TrimEnd(Path.DirectorySeparatorChar))!;
        static string[] Lines(IEnumerable<string> unit) => [.. unit.Where(l => l.Length > 0 && !l.StartsWith('#') && !l.StartsWith("ExecStart=", StringComparison.Ordinal))];
        var packaged = File.ReadAllLines(Path.Combine(folder, "packaging", "ictbaden-setzerei.service"));
        Assert.Equal(Lines(CommandLine.Service.UnitText("/opt/ictbaden/setzerei/setzerei", DataFolder.DefaultPath(), null).Split('\n')), Lines(packaged));
        Assert.Contains("ExecStart=/opt/ictbaden/setzerei/setzerei --data /var/lib/ictbaden/setzerei", packaged);
    }

    private static async Task<(string Output, string Error)> RunAsync(int exitCode, string? input, params string[] arguments)
    {
        using var process = Start(arguments);
        if (input is not null) await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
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
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false), UseShellExecute = false };
        start.ArgumentList.Add(typeof(CommandLine).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var name in Configuration.EnvironmentNames) start.Environment.Remove(name);
        return Process.Start(start)!;
    }
}
