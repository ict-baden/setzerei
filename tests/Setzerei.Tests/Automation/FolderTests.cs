// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Setzerei.Core;
using Setzerei.Core.Automation;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Automation;

/// <summary>Ordner, in die auch andere schreiben: Verknüpfungen, schwierige Dateien, Löschen mit wartenden Eingaben.</summary>
public sealed class FolderTests
{
    private const string Row = "Artikel;Menge\n{0};1\n";

    [Fact]
    public async Task A_done_folder_that_leads_away_is_not_followed()
    {
        await using var server = await AutomationServer.StartAsync();
        var foreign = Foreign(server);
        // Von Anfang an: Die Automatik beginnt gar nicht erst.
        var link = Link(Path.Combine(server.In, "done"), foreign);
        server.Drop("a.csv", string.Format(Row, 1));
        var (id, _) = await server.ActivateAsync(server.Folder());
        await ProblemAsync(server, id, AutomationErrors.FolderNotAllowed);
        Assert.True(File.Exists(Path.Combine(server.In, "a.csv")));
        Assert.Equal(AutomationErrors.FolderNotAllowed.Code, (string)(await TestAsync(server, id))["error"]!["code"]!);
        Assert.Empty(server.Device.Jobs);

        link.Dispose();
        await server.RunsAsync(id);
        await AutomationServer.UntilAsync(() => File.Exists(Path.Combine(server.In, "done", "a.csv")), "Datei erledigt");

        // Und erst danach: Die gedruckte Datei bleibt liegen, bis der Ordner wieder stimmt.
        server.Device.Mode = SimulatorMode.Refuse;
        server.Drop("b.csv", string.Format(Row, 2));
        await AutomationServer.UntilAsync(async () => (int)(await server.DetailAsync(id))["waiting"]! == 1, "Eingabe angenommen");
        Directory.Move(Path.Combine(server.In, "done"), Path.Combine(server.Root, "beiseite"));
        using var later = Link(Path.Combine(server.In, "done"), foreign);
        server.Device.Mode = SimulatorMode.Normal;
        var run = (string)(await server.RunsAsync(id, 2))[1]["id"]!;
        await AutomationServer.UntilAsync(async () => (string?)(await server.Admin.GetAsync($"/automation-runs/{run}").Ok())["replies"]!.AsArray().FirstOrDefault()?["error"]?["error"]?["code"] == AutomationErrors.FolderNotAllowed.Code, "Rückmeldung verweigert");
        Assert.Equal(["fremd.txt"], Directory.GetFiles(foreign).Select(Path.GetFileName));
        Assert.EndsWith("_b.csv", Assert.Single(Directory.GetFiles(Path.Combine(server.In, InputFiles.WorkFolder, id))), StringComparison.Ordinal);
        Assert.Equal(["1", "2"], AutomationServer.Articles(server.Device));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_work_folder_that_leads_away_is_not_read(bool inside)
    {
        await using var server = await AutomationServer.StartAsync();
        var (id, _) = await server.ActivateAsync(server.Folder());
        await AutomationServer.UntilAsync(() => Directory.Exists(Path.Combine(server.In, InputFiles.WorkFolder, id)), "Ordner überwacht");
        await server.Admin.PostAsync($"/automations/{id}/stop").Ok();
        await AutomationServer.UntilAsync(() => server.Engine.Active == 0, "ruht");
        var foreign = Path.Combine(Foreign(server), id);
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "geheim.csv"), string.Format(Row, 99));
        Directory.Delete(Path.Combine(server.In, InputFiles.WorkFolder), true);
        if (inside) Directory.CreateDirectory(Path.Combine(server.In, InputFiles.WorkFolder));
        using var link = inside ? Link(Path.Combine(server.In, InputFiles.WorkFolder, id), foreign) : Link(Path.Combine(server.In, InputFiles.WorkFolder), Path.GetDirectoryName(foreign)!);
        await server.Admin.PostAsync($"/automations/{id}/start", new { trial = false }).Ok();
        await ProblemAsync(server, id, AutomationErrors.FolderNotAllowed);
        Assert.True(File.Exists(Path.Combine(foreign, "geheim.csv")));
        Assert.Empty(server.Device.Jobs);
    }

    [DbTheory]
    public async Task One_unreadable_file_does_not_stop_the_others(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        server.Drop("1.csv", string.Format(Row, 1));
        server.Drop("2.csv", string.Format(Row, 2));
        var locked = Path.Combine(server.In, "1.csv");
        using (Deny(locked))
        {
            var (id, _) = await server.ActivateAsync(server.Folder(f => f with { Order = FileOrder.Name }));
            Assert.Equal("2.csv", (string)(await server.RunsAsync(id))[0]["inputName"]!);
            await ProblemAsync(server, id, AutomationErrors.FilesSkipped);
            var args = (await server.DetailAsync(id))["problem"]!["args"]!;
            Assert.Equal((1, "1.csv"), ((int)args["count"]!, (string)args["name"]!));
            server.Drop("3.csv", string.Format(Row, 3));
            await server.RunsAsync(id, 2);
            Assert.Equal(["2", "3"], AutomationServer.Articles(server.Device));
            Assert.True(File.Exists(locked));
        }
        // Sobald sie sich lesen lässt, kommt sie dran, und die Störung verschwindet.
        var automation = (string)(await server.Admin.GetAsync("/automations").Ok())["items"]![0]!["id"]!;
        await server.RunsAsync(automation, 3);
        await AutomationServer.UntilAsync(async () => (string)(await server.DetailAsync(automation))["state"]! == "running", "Störung vorbei");
        Assert.Equal(["2", "3", "1"], AutomationServer.Articles(server.Device));
    }

    [DbTheory]
    public async Task The_longest_file_names_work_and_keep_their_name(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        string Name(char fill, int length) => new string(fill, length - 4) + ".csv";
        var names = new[] { Name('a', 240), Name('b', 255), Name('c', 255) };
        server.Drop(names[0], string.Format(Row, 1));
        server.Drop(names[1], string.Format(Row, 2));
        server.Drop(names[2], string.Format(Row, "abc"));
        Directory.CreateDirectory(Path.Combine(server.In, "done"));
        File.WriteAllText(Path.Combine(server.In, "done", names[1]), "schon da");
        var (id, _) = await server.ActivateAsync(server.Folder(f => f with { Order = FileOrder.Name }));
        var runs = await server.RunsAsync(id, 3);
        Assert.Equal(names, runs.Select(r => (string)r["inputName"]!));
        Assert.Equal(["done", "done", "failed"], runs.Select(r => (string)r["state"]!));
        Assert.Equal(["1", "2"], AutomationServer.Articles(server.Device));
        await AutomationServer.UntilAsync(() => Directory.GetFiles(Path.Combine(server.In, InputFiles.WorkFolder, id)).Length == 0, "alles weggeräumt");
        Assert.True(File.Exists(Path.Combine(server.In, "done", names[0])));
        Assert.Equal("schon da", File.ReadAllText(Path.Combine(server.In, "done", names[1])));
        Assert.Equal(3, Directory.GetFiles(Path.Combine(server.In, "done")).Length);
        Assert.True(File.Exists(Path.Combine(server.In, "failed", names[2])));
        Assert.Single(Directory.GetFiles(Path.Combine(server.In, "failed"), "*.error.txt"));
    }

    [DbTheory]
    public async Task Deleting_returns_waiting_files(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var id = await WaitingAsync(server);
        var work = Path.Combine(server.In, InputFiles.WorkFolder, id);
        // Gerade umbenannt, aber noch nicht angenommen, und ein Name, den es im Eingang wieder gibt.
        File.WriteAllText(Path.Combine(work, $"{Ids.New()}_neu.csv"), string.Format(Row, 7));
        server.Drop("2.csv", "inzwischen neu");
        var detail = await server.DetailAsync(id);
        Assert.Equal(3, (int)detail["waiting"]!);
        await server.Admin.DeleteAsync($"/automations/{id}", ("If-Match", $"\"{(int)detail["version"]!}\"")).Ok(HttpStatusCode.NoContent);
        var files = Directory.GetFiles(server.In).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(5, files.Count);
        Assert.Subset(files.ToHashSet(), new HashSet<string?> { "1.csv", "2.csv", "3.csv", "neu.csv" });
        Assert.Equal("inzwischen neu", File.ReadAllText(Path.Combine(server.In, "2.csv")));
        Assert.Equal(string.Format(Row, 2), File.ReadAllText(Path.Combine(server.In, files.Single(f => f!.StartsWith("2.2", StringComparison.Ordinal))!)));
        Assert.False(Directory.Exists(Path.Combine(server.In, InputFiles.WorkFolder)));
        Assert.False(Directory.Exists(Path.Combine(server.In, "failed")));
        Assert.Contains("filesReturned", (await server.Admin.GetAsync("/audit?limit=5").Ok()).Text);
        Assert.Empty(server.Device.Jobs);
    }

    [DbTheory]
    public async Task Deleting_without_the_folder_needs_a_clear_yes(DatabaseKind kind)
    {
        await using var server = await AutomationServer.StartAsync(kind);
        var id = await WaitingAsync(server);
        Directory.Move(server.In, server.In + "-weg");
        var version = ("If-Match", $"\"{(int)(await server.DetailAsync(id))["version"]!}\"");
        var refused = await server.Admin.DeleteAsync($"/automations/{id}", version).Fails(AutomationErrors.FilesNotReturned);
        Assert.Equal(3, (int)refused["error"]!["args"]!["count"]!);
        // Nichts ist verloren: Kommt der Ordner zurück und startet jemand sie wieder, druckt sie.
        Assert.Equal(3, (int)(await server.DetailAsync(id))["waiting"]!);
        await server.Admin.DeleteAsync($"/automations/{id}?leaveFiles=true", version).Ok(HttpStatusCode.NoContent);
        await server.Admin.GetAsync($"/automations/{id}").Fails(CommonErrors.NotFound);
        Assert.Equal(3, Directory.GetFiles(Path.Combine(server.In + "-weg", InputFiles.WorkFolder, id)).Length);
    }

    /// <summary>Angehaltene Automatik mit drei angenommenen, noch nicht verarbeiteten Dateien.</summary>
    private static async Task<string> WaitingAsync(AutomationServer server)
    {
        var user = await server.UserAsync("drucker", BuiltInRoles.Operator);
        var (id, _) = await server.ActivateAsync(server.Folder(f => f with { Order = FileOrder.Name }) with { RunAs = new RunAsAccount(PrincipalKind.User, user.Id) });
        await server.Server.Get<UserService>().BulkAsync(server.Server.System, "lock", [user.Id]);
        for (var i = 1; i <= 3; i++) server.Drop($"{i}.csv", string.Format(Row, i));
        await AutomationServer.UntilAsync(async () => (int)(await server.DetailAsync(id))["waiting"]! == 3, "drei warten");
        await server.Admin.PostAsync($"/automations/{id}/stop").Ok();
        await AutomationServer.UntilAsync(() => server.Engine.Active == 0, "ruht");
        return id;
    }

    private static async Task<JsonNode> TestAsync(AutomationServer server, string id) =>
        (await server.Admin.PostAsync("/automations/test-source", new { automationId = id, definition = (await server.DetailAsync(id))["definition"]!.DeepClone() }).Ok()).Json;

    private static Task ProblemAsync(AutomationServer server, string id, ErrorCode error) =>
        AutomationServer.UntilAsync(async () => (string?)(await server.DetailAsync(id))["problem"]?["code"] == error.Code, $"Störung {error.Code}");

    /// <summary>Ordner außerhalb der eingetragenen, in dem etwas liegt.</summary>
    private static string Foreign(AutomationServer server)
    {
        var folder = Directory.CreateDirectory(Path.Combine(server.Server.Options.DataFolder, "fremd")).FullName;
        File.WriteAllText(Path.Combine(folder, "fremd.txt"), "x");
        return folder;
    }

    /// <summary>Verknüpfung auf einen Ordner; unter Windows als Verbindungspunkt, der keine besonderen Rechte braucht. <c>Dispose</c> entfernt sie.</summary>
    private static Restore Link(string path, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(path, target);
            return new Restore(() => Directory.Delete(path));
        }
        using var process = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", path, target }, CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return new Restore(() => Directory.Delete(path));
    }

    /// <summary>Nimmt dem Server das Recht, eine Datei zu lesen; <c>Dispose</c> gibt es zurück.</summary>
    private static Restore Deny(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, UnixFileMode.None);
            return new Restore(() =>
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, mode);
            });
        }
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        Change(security => security.AddAccessRule(rule));
        return new Restore(() => Change(security => security.RemoveAccessRule(rule)));

        void Change(Action<FileSecurity> change)
        {
            if (!OperatingSystem.IsWindows()) return;
            var file = new FileInfo(path);
            var security = file.GetAccessControl();
            change(security);
            file.SetAccessControl(security);
        }
    }

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
