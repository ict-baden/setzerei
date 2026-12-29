// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Setzerei.Client;
using Setzerei.Core.Data;
using Setzerei.Core.Demo;
using Setzerei.Tests.Approval;
using Setzerei.Tests.Automation;
using Setzerei.Tests.Library;
using Setzerei.Tests.Printers;

namespace Setzerei.Tests.Clients;

/// <summary>Das Paket für Programme gegen den ganzen Server: Anmeldung, Arbeit an einer Vorlage, Freigabe, Druck, Änderungen.</summary>
public sealed class ClientPackageTests
{
    [DbTheory]
    public async Task A_program_edits_releases_and_prints_a_template(DatabaseKind kind)
    {
        await using var bench = await ApprovalBench.StartAsync(kind, AutomationServer.Register());
        var server = bench.Server;
        await using var device = PrinterSimulator.Start("Lager");
        await server.AddPrinterAsync("Lager", device.Address);
        var (folder, _) = await bench.FolderAsync("Versand");
        var store = new Store();
        using var greta = Connect(server, store);
        Assert.False(await greta.HasSignInAsync());
        await Assert.ThrowsAsync<SignInRequiredException>(() => greta.SessionAsync());
        Assert.True((await greta.RequireCompatibleAsync()).Has("checkOut"));
        Assert.Equal("Greta", (await SignInAsync(greta, server, "greta"))!.Name);
        var session = await greta.SessionAsync();
        Assert.True(session.May("print.submit"));
        Assert.True(session.Library.Versioning);

        var tree = await greta.Library.FoldersAsync();
        Assert.Contains(FolderRight.Write, tree.Items.Single(f => f.Id == folder).Rights);
        var first = Samples.Template("Erster");
        var made = await greta.Library.UploadAsync(folder, "Paket.plakette", first, comment: "Neu");
        Assert.Equal(("created", "1.0", "Neu"), (made.Result, made.File.Revision, made.File.Comment));
        var id = made.File.Id;
        Assert.Equal(SetzereiErrors.NameTaken, (await Assert.ThrowsAsync<SetzereiException>(() => greta.Library.UploadAsync(folder, "Paket.plakette", first))).Code);

        // Öffnen, auschecken, Zwischenstand, einchecken.
        var copy = (await greta.Library.DownloadAsync(id))!;
        Assert.Equal(first, copy.Bytes);
        Assert.Null(await greta.Library.DownloadAsync(id, known: copy.Sha256));
        Assert.True(made.File.Can("checkOut"));
        Assert.True((await greta.Library.CheckOutAsync(id)).CheckedOut!.Mine);
        await greta.Library.SaveWorkingCopyAsync(id, Samples.Template("Halb fertig"));
        Assert.Equal(Samples.Template("Halb fertig"), (await greta.Library.DownloadAsync(id, "working"))!.Bytes);
        // Den Zwischenstand auf einem anderen Rechner weiterbearbeiten: auch seine Verweise, für andere nicht
        Assert.Empty(await greta.Library.ReferencesAsync(id, "working"));
        using var fiona = Connect(server);
        await SignInAsync(fiona, server, "admin");
        Assert.Equal(SetzereiErrors.CheckedOut, (await Assert.ThrowsAsync<SetzereiException>(() => fiona.Library.ReferencesAsync(id, "working"))).Code);
        var held = await fiona.Library.FindAsync("Versand/Paket.plakette");
        Assert.Contains("Greta", await fiona.DescribeAsync(held.Actions["checkOut"]!), StringComparison.Ordinal);
        var refused = await Assert.ThrowsAsync<SetzereiException>(() => fiona.Library.CheckOutAsync(id));
        Assert.Equal((SetzereiErrors.CheckedOut, HttpStatusCode.Conflict), (refused.Code, refused.Status));
        Assert.Contains("Greta", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("library.", refused.Message, StringComparison.Ordinal);
        var saved = await greta.Library.CheckInAsync(id, comment: "Text geändert");
        Assert.Equal(("revised", "1.1"), (saved.Result, saved.File.Revision));
        Assert.Equal([("1.1", RevisionOrigin.CheckedIn), ("1.0", RevisionOrigin.Uploaded)], (await greta.Library.RevisionsAsync(id)).Select(r => (r.Number, r.Origin)));

        // Ohne Auschecken: Wer auf einem alten Stand speichert, überschreibt nichts.
        var newer = await fiona.Library.SaveAsync(id, Samples.Template("Von nebenan"), saved.File.Version);
        Assert.Equal(SetzereiErrors.VersionConflict, (await Assert.ThrowsAsync<SetzereiException>(() => greta.Library.SaveAsync(id, Samples.Template("Zu spät"), saved.File.Version))).Code);
        Assert.Equal("1.2", newer.File.Revision);
        Assert.Equal("unchanged", (await greta.Library.SaveAsync(id, Samples.Template("Von nebenan"), newer.File.Version)).Result);

        // Freigeben.
        var draft = (await greta.Approval.GetAsync(id)).Draft!;
        Assert.Equal(ApprovalStatus.InWork, draft.Step.Status);
        await greta.Approval.MoveAsync(id, draft, draft.Transitions.First(t => t.Refusal is null).To);
        var again = await Assert.ThrowsAsync<SetzereiException>(() => greta.Approval.MoveAsync(id, draft, draft.Transitions[0].To));
        Assert.DoesNotContain("approval.", again.Message, StringComparison.Ordinal);
        Assert.Equal(ApprovalStatus.Locked, (await greta.Library.FileAsync(id)).State!.Status);
        await bench.MoveAsync(bench.Frank, id, "released");
        Assert.NotNull((await greta.Approval.GetAsync(id)).Released);

        // Drucken: derselbe Schlüssel nur einmal.
        var printer = Assert.Single(await greta.Printing.PrintersAsync(60, 30));
        Assert.Equal("Lager", printer.Name);
        var form = await greta.Printing.FormAsync(id);
        Assert.Equal(["Artikel"], form.Fields.Select(f => f.Name));
        var order = new PrintOrder { Template = id, Printer = printer.Id, Values = new Dictionary<string, string> { ["Artikel"] = "0815" }, Quantity = 2 };
        Assert.Equal(2, (await greta.Printing.CheckAsync(order)).Labels);
        var wrong = await Assert.ThrowsAsync<SetzereiException>(() => greta.Printing.CheckAsync(order with { Values = new Dictionary<string, string> { ["Artikle"] = "0815" } }));
        Assert.Contains("values.Artikle", wrong.Fields.Keys);
        var job = await greta.Printing.PrintAsync(order, "L-88", TimeSpan.FromSeconds(20));
        Assert.True(job.Finished, job.State.ToString());
        Assert.True((await greta.Printing.PrintAsync(order, "L-88")).Repeated);
        Assert.Equal(job.Id, (await greta.Printing.JobAsync(job.Id, TimeSpan.FromSeconds(1))).Id);
        Assert.Single(device.Jobs);

        // Nur die Fassung, die vor der Person liegt: Eine andere wird weder geprüft noch gedruckt.
        Assert.True((await greta.CompatibilityAsync()).Has("expectedRevision"));
        var revisions = await greta.Library.RevisionsAsync(id);
        var seen = order with { ExpectedRevisionId = revisions[0].Id };
        var stale = order with { ExpectedRevisionId = revisions[1].Id };
        Assert.Equal(2, (await greta.Printing.CheckAsync(seen)).Labels);
        foreach (var attempt in new Func<Task>[] { () => greta.Printing.CheckAsync(stale), () => greta.Printing.PrintAsync(stale, "L-89"), () => greta.Printing.PdfAsync(stale) })
        {
            var changed = await Assert.ThrowsAsync<SetzereiException>(attempt);
            Assert.Equal((SetzereiErrors.RevisionChanged, HttpStatusCode.Conflict), (changed.Code, changed.Status));
            Assert.Contains(revisions[0].Number, changed.Message, StringComparison.Ordinal);
        }
        Assert.Single(device.Jobs);
        // Der abgelehnte Auftrag hat seinen Schlüssel nicht verbraucht.
        Assert.False((await greta.Printing.PrintAsync(seen, "L-89", TimeSpan.FromSeconds(20))).Repeated);
        Assert.True((await greta.Printing.PrintAsync(seen, "L-89")).Repeated);
        Assert.Equal(2, device.Jobs.Count);
        Assert.Equal(Samples.Png()[..4], (await greta.Printing.PreviewAsync(id, order.Values))[..4]);
        Assert.Equal(Samples.Png()[..4], (await greta.Library.PreviewAsync(id, size: 200))[..4]);
        Assert.Equal("%PDF"u8.ToArray(), (await greta.Printing.PdfAsync(order))[..4]);

        await greta.SignOutAsync();
        Assert.Null(store.Tokens);
        await Assert.ThrowsAsync<SignInRequiredException>(() => greta.SessionAsync());
    }

    [DbTheory]
    public async Task Sign_in_lasts_across_hours_processes_and_lost_answers(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var store = new Store();
        var wire = new Wire(server);
        using var one = Connect(server, store, wire);
        using var two = Connect(server, store);
        await SignInAsync(one, server, "admin");
        await two.SessionAsync();

        server.Time.Advance(TimeSpan.FromMinutes(61));
        wire.Requests.Clear();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => one.SessionAsync()));
        Assert.Single(wire.Requests, r => r.EndsWith("/client/refresh", StringComparison.Ordinal)); // acht Anfragen, ein Tausch
        await two.SessionAsync(); // der andere Prozess findet den neuen Schlüssel in der gemeinsamen Ablage
        Assert.Equal(2, store.Saved);

        // Der Server hat getauscht, aber die Antwort ging unterwegs verloren.
        server.Time.Advance(TimeSpan.FromMinutes(61));
        wire.LoseAnswerOf = "/client/refresh";
        await Assert.ThrowsAsync<HttpRequestException>(() => one.SessionAsync());
        await one.SessionAsync();

        // In der Setzerei entzogen: Das Programm vergisst die Anmeldung und sagt es.
        var browser = await server.SignInAsync();
        var program = (string)(await browser.GetAsync("/me/programs").Ok())["items"]![0]!["id"]!;
        await browser.DeleteAsync($"/me/programs/{program}").Ok();
        var ended = await Assert.ThrowsAsync<SignInRequiredException>(() => one.SessionAsync());
        Assert.Equal(SetzereiErrors.ProgramSignInRequired, ended.Code);
        Assert.Null(store.Tokens);
        Assert.False(await one.HasSignInAsync());
    }

    [Fact]
    public async Task The_person_may_refuse_and_an_api_key_needs_no_person()
    {
        await using var server = await SetzereiFixture.StartAsync();
        using var program = Connect(server);
        var browser = await server.SignInAsync();
        var refused = await Assert.ThrowsAsync<SetzereiException>(() => program.SignInAsync(async prompt => await browser.PostAsync($"/client/requests/{prompt.Code}/deny").Ok()));
        Assert.Equal(SetzereiErrors.ProgramDenied, refused.Code);

        var role = await server.BuiltInRoleAsync(Setzerei.Core.Security.BuiltInRoles.Operator);
        var key = (string)(await browser.PostAsync("/api-clients", new { name = "ERP", roleIds = new[] { role } }).Ok())["key"]!;
        using var erp = Connect(server, options: o => o with { ApiKey = key });
        Assert.Equal(ActorKind.ApiClient, (await erp.SessionAsync()).User.Kind);
        using var wrong = Connect(server, options: o => o with { ApiKey = "stz_falsch" });
        Assert.Equal("SET-1040", (await Assert.ThrowsAsync<SetzereiException>(() => wrong.SessionAsync())).Code);
    }

    [Theory]
    [InlineData("https://etiketten.example/#/geraet", "https://etiketten.example/#/geraet/BCDF-GHJK", false)]
    [InlineData("https://ETIKETTEN.example:8443/#/geraet", "https://etiketten.example:8443/#/geraet/BCDF-GHJK", false)]
    [InlineData("https://anmeldung.example/geraet", "https://anmeldung.example/geraet/BCDF-GHJK", true)]
    [InlineData("http://localhost:9320/#/geraet", "http://localhost:9320/#/geraet/BCDF-GHJK", true)]
    [InlineData("http://etiketten.example/#/geraet", "http://etiketten.example/#/geraet/BCDF-GHJK", null)]
    [InlineData("https://etiketten.example/#/geraet", "https://anmeldung.example/geraet/BCDF-GHJK", null)]
    [InlineData("https://etiketten.example@anmeldung.example/", "https://etiketten.example@anmeldung.example/", null)]
    [InlineData("", "https://etiketten.example/#/geraet/BCDF-GHJK", null)]
    [InlineData("/#/geraet", "https://etiketten.example/#/geraet/BCDF-GHJK", null)]
    [InlineData("file:///C:/Windows/System32/calc.exe", "file:///C:/Windows/System32/calc.exe", null)]
    public async Task The_browser_opens_only_an_encrypted_page_and_strange_hosts_are_named(string page, string link, bool? other)
    {
        using var wire = new Answering(r => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create<object>(r.RequestUri!.AbsolutePath.EndsWith("/client/sign-in", StringComparison.Ordinal)
                ? new { deviceCode = "geheim", userCode = "BCDF-GHJK", verificationUrl = page, verificationUrlComplete = link, expiresIn = 600, interval = 1 }
                : new { status = "approved", accessToken = "a", expiresIn = 3600, refreshToken = "r", user = new { id = "1", name = "Greta", kind = "user" } }),
        });
        using var client = new SetzereiClient(new Uri("https://etiketten.example"), new SetzereiClientOptions { Program = "Plakette", Handler = wire, Time = new QuickTime(TimeProvider.System) });
        SignInPrompt? shown = null;
        var signIn = client.SignInAsync(prompt => { shown = prompt; return Task.CompletedTask; });
        if (other is null)
        {
            Assert.Equal(SetzereiErrors.SignInAddress, (await Assert.ThrowsAsync<SetzereiException>(() => signIn)).Code);
            Assert.Null(shown);
            return;
        }
        Assert.Equal("Greta", (await signIn)!.Name);
        Assert.Equal(other, shown!.OtherHost);
    }

    [Fact]
    public async Task Signing_out_forgets_the_access_before_the_server_answers()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var store = new Store();
        using (var program = Connect(server, store)) await SignInAsync(program, server, "admin");
        Assert.NotNull(store.Tokens);
        // Der Server antwortet nie
        using var wire = new Answering(null);
        using var hanging = new SetzereiClient(new Uri("http://localhost"), new SetzereiClientOptions { Program = "Plakette", Tokens = store, Handler = wire, Time = server.Time });
        using var stop = new CancellationTokenSource();
        var signOut = hanging.SignOutAsync(stop.Token);
        while (wire.Seen.Count == 0) await Task.Delay(10);
        Assert.Null(store.Tokens);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signOut);
        Assert.False(await hanging.HasSignInAsync());
    }

    [DbTheory]
    public async Task Changes_arrive_in_order_and_after_a_broken_connection(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var wire = new Wire(server);
        using var program = Connect(server, wire: wire);
        await SignInAsync(program, server, "admin");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var seen = new List<string>();
        var position = "";
        await foreach (var changes in program.Library.WatchAsync(ct: stop.Token))
        {
            position = changes.Next;
            seen.AddRange(changes.Items.Select(c => $"{c.Name} {c.Change}"));
            if (seen.Count == 0)
            {
                wire.Broken = 3;
                await server.PutAsync("A.plakette", Samples.Template());
            }
            else if (seen.Count == 1)
            {
                await server.PutAsync("B.plakette", Samples.Template());
            }
            else
            {
                break;
            }
        }
        Assert.Equal(["A.plakette created", "B.plakette created"], seen);
        Assert.Equal(0, wire.Broken);
        Assert.Empty((await program.Library.ChangesAsync(position)).Items);

        // Der Stand gehört zu einem anderen Server oder zu einer zurückgespielten Sicherung.
        var gone = await Assert.ThrowsAsync<SetzereiException>(async () =>
        {
            await foreach (var _ in program.Library.WatchAsync("fremd-1", ct: stop.Token)) Assert.Fail("Es gibt nichts mehr.");
        });
        Assert.Equal(SetzereiErrors.ChangesGone, gone.Code);
    }

    [Fact]
    public async Task Watching_and_searching_work_from_a_program()
    {
        await using var server = await SetzereiFixture.StartAsync();
        using var program = Connect(server);
        await SignInAsync(program, server, "admin");
        for (var i = 0; i < 5; i++) await server.PutAsync($"Lager/Regal {i}.plakette", Samples.Template($"Fach {i}"));
        var found = new List<string>();
        await foreach (var file in program.Library.AllFilesAsync(new FileQuery { Deep = true, Text = "text:fach", Sort = "-name", Limit = 2, Filters = new Dictionary<string, string> { ["kind"] = "template" } })) found.Add(file.Name);
        Assert.Equal(["Regal 4.plakette", "Regal 3.plakette", "Regal 2.plakette", "Regal 1.plakette", "Regal 0.plakette"], found);

        var folder = (await program.Library.FoldersAsync()).Items.Single();
        await program.Watches.WatchFolderAsync(folder.Id, mail: true);
        var (_, other) = await server.AccountAsync(Samples.Editor, []);
        await server.PutAsync("Lager/Neu.plakette", Samples.Template(), other);
        var news = await program.Watches.NewsAsync();
        Assert.Equal(("Neu.plakette", 1), (Assert.Single(news.Items).Change.Name, news.Unseen));
        await program.Watches.SeenAsync(news.Position);
        Assert.Equal(0, (await program.Watches.NewsAsync()).Unseen);
        await program.Watches.RemoveAsync(Assert.Single(await program.Watches.ListAsync()));
        Assert.Empty(await program.Watches.ListAsync());
        Assert.Equal($"http://localhost/#/vorlagen/datei/{news.Items[0].Change.Id}", program.PageOf(await program.Library.FileAsync(news.Items[0].Change.Id)).ToString());
    }

    [Fact]
    public async Task A_template_names_the_files_it_needs()
    {
        await using var server = await SetzereiFixture.StartAsync();
        using var program = Connect(server);
        await SignInAsync(program, server, "admin");
        await server.FolderAsync("Lager");
        var logo = await server.PutAsync("Bilder/Logo.png", Samples.Png());
        var template = await server.PutAsync("Lager/Regal.plakette", Samples.Template(change: l =>
        {
            Samples.Add(l, new Plakette.Core.Model.ImageItem { Name = "Logo", Path = "../Bilder/Logo.png", WidthMm = 20, HeightMm = 10 });
            Samples.Add(l, new Plakette.Core.Model.ImageItem { Name = "Fehlt", Path = "Fehlt.png", WidthMm = 20, HeightMm = 10 });
        }));
        var files = (await program.Library.ReferencesAsync(template.Id)).Where(r => r.Kind == "file").OrderBy(r => r.Name, StringComparer.Ordinal).ToList();
        Assert.Equal([new TemplateReference("file", "../Bilder/Logo.png", logo.Id), new TemplateReference("file", "Fehlt.png", null)], files);
        Assert.Equal(Samples.Png(), (await program.Library.DownloadAsync(logo.Id))!.Bytes);
    }

    [Fact]
    public async Task A_program_tidies_up_the_library()
    {
        await using var server = await SetzereiFixture.StartAsync();
        using var program = Connect(server);
        await SignInAsync(program, server, "admin");
        var library = program.Library;
        var from = await library.CreateFolderAsync(null, "Alt");
        var to = await library.CreateFolderAsync(null, "Neu");
        var file = (await library.UploadAsync(from.Id, "Regal.plakette", Samples.Template("Eins"))).File;
        Assert.Equal("Alt/Bilder/Logos/Logo.png", (await library.UploadAsync(from.Id, "Logo.png", Samples.Png(), path: "Bilder/Logos")).File.Path);

        var renamed = await library.RenameAsync(file.Id, "Fach.plakette", file.Version);
        Assert.Equal("Alt/Fach.plakette", renamed.Path);
        Assert.Equal(SetzereiErrors.VersionConflict, (await Assert.ThrowsAsync<SetzereiException>(() => library.RenameAsync(file.Id, "Spät.plakette", file.Version))).Code);

        await library.UploadAsync(to.Id, "Fach.plakette", Samples.Template("Anderes"));
        await library.MoveAsync(file.Id, to.Id);
        var moved = await library.FileAsync(file.Id);
        Assert.StartsWith("Neu/Fach", moved.Path, StringComparison.Ordinal);
        Assert.NotEqual("Neu/Fach.plakette", moved.Path);
        // Eine Ablehnung steht in der Antwort, nicht im Status: Sie darf nicht als Erfolg durchgehen
        var refused = await Assert.ThrowsAsync<SetzereiException>(() => library.MoveAsync("gibt-es-nicht", to.Id));
        Assert.DoesNotContain("library.", refused.Message, StringComparison.Ordinal);

        var second = (await library.SaveAsync(file.Id, Samples.Template("Zwei"), moved.Version)).File;
        var back = await library.RollbackAsync(file.Id, moved.Revision!, "Doch die erste");
        Assert.NotEqual(second.Revision, back.Revision);
        Assert.Equal(Samples.Template("Eins"), (await library.DownloadAsync(file.Id))!.Bytes);
        Assert.Equal(3, (await library.RevisionsAsync(file.Id)).Count);

        Assert.Equal(SetzereiErrors.VersionConflict, (await Assert.ThrowsAsync<SetzereiException>(() => library.DeleteAsync(file.Id, second.Version))).Code);
        await library.DeleteAsync(file.Id, back.Version);
        Assert.Equal(SetzereiErrors.NotFound, (await Assert.ThrowsAsync<SetzereiException>(() => library.FileAsync(file.Id))).Code);
    }

    [Fact]
    public async Task Nothing_leaves_the_computer_unencrypted_or_for_another_server()
    {
        var options = new SetzereiClientOptions { Program = "Plakette" };
        Assert.Throws<ArgumentException>(() => new SetzereiClient(new Uri("http://etiketten.example"), options));
        Assert.Throws<ArgumentException>(() => new SetzereiClient(new Uri("ftp://etiketten.example"), options));
        using (var plain = new SetzereiClient(new Uri("http://127.0.0.1:9320/#/vorlagen"), options)) Assert.Equal("http://127.0.0.1:9320/", plain.Address.ToString());
        using (var nested = new SetzereiClient(new Uri("https://firma.example/etiketten"), options)) Assert.Equal("https://firma.example/etiketten/", nested.Address.ToString());

        var foreign = new Answering(_ => new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://anderswo.example/") } });
        using var client = new SetzereiClient(new Uri("https://etiketten.example"), options with { Handler = foreign, ApiKey = "stz_geheim" });
        var moved = await Assert.ThrowsAsync<SetzereiException>(() => client.SessionAsync());
        Assert.Contains("https://anderswo.example/", moved.Message, StringComparison.Ordinal);
        Assert.Equal("https://etiketten.example/api/v1/client/session", Assert.Single(foreign.Seen));
        using var proxy = new SetzereiClient(new Uri("https://etiketten.example"), options with { Handler = new Answering(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>") }), ApiKey = "stz_geheim" });
        Assert.Equal((HttpStatusCode.BadGateway, ""), await CodeAsync(proxy.SessionAsync()));
        using var damaged = new SetzereiClient(new Uri("https://etiketten.example"), options with { Handler = new Answering(_ => new HttpResponseMessage { Headers = { ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"00\"") }, Content = new ByteArrayContent([1, 2, 3]) }), ApiKey = "stz_geheim" });
        await Assert.ThrowsAsync<HttpRequestException>(() => damaged.Library.DownloadAsync("f1"));
        using var slow = new SetzereiClient(new Uri("https://etiketten.example"), options with { Handler = new Answering(null), ApiKey = "stz_geheim", Timeout = TimeSpan.FromMilliseconds(50) });
        Assert.IsType<TimeoutException>((await Assert.ThrowsAsync<HttpRequestException>(() => slow.SessionAsync())).InnerException);
        Assert.DoesNotContain("geheim", new SetzereiTokens("geheim", default, "geheim", null).ToString(), StringComparison.Ordinal);

        static async Task<(HttpStatusCode, string)> CodeAsync(Task call)
        {
            var error = await Assert.ThrowsAsync<SetzereiException>(() => call);
            return (error.Status, error.Code);
        }
    }

    [Fact]
    public async Task A_print_is_repeated_after_a_lost_answer_but_never_doubled()
    {
        await using var bench = await ApprovalBench.StartAsync(services: AutomationServer.Register());
        var server = bench.Server;
        await using var device = PrinterSimulator.Start("Lager");
        await server.AddPrinterAsync("Lager", device.Address);
        await server.PutAsync("Paket.plakette", Samples.Template());
        var wire = new Wire(server);
        using var program = Connect(server, wire: wire);
        await SignInAsync(program, server, "admin");
        wire.LoseAnswerOf = "/print/jobs";
        var job = await program.Printing.PrintAsync(new PrintOrder { Template = "Paket", Printer = "Lager" });
        Assert.True(job.Repeated);
        await program.Printing.JobAsync(job.Id, TimeSpan.FromSeconds(20));
        Assert.Single(device.Jobs);
    }

    [Fact]
    public async Task A_proxy_that_gives_up_waiting_does_not_lead_to_a_second_print()
    {
        await using var server = await SetzereiFixture.StartAsync();
        await using var device = PrinterSimulator.Start("Lager");
        await server.AddPrinterAsync("Lager", device.Address);
        await server.PutAsync("Paket.plakette", Samples.Template());
        var wire = new Wire(server);
        using var program = Connect(server, wire: wire);
        await SignInAsync(program, server, "admin");
        (wire.LoseAnswerOf, wire.GivesUp) = ("/print/jobs", HttpStatusCode.GatewayTimeout);
        var job = await program.Printing.PrintAsync(new PrintOrder { Template = "Paket", Printer = "Lager" }, wait: TimeSpan.FromSeconds(20));
        Assert.True(job.Repeated);
        await program.Printing.JobAsync(job.Id, TimeSpan.FromSeconds(20));
        Assert.Single(device.Jobs);
        Assert.Equal(["?wait=20", ""], wire.PrintQueries); // nach dem Aufgeben des Proxys gleich nach dem Stand fragen
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData(null)]
    public async Task When_the_outcome_stays_open_the_program_learns_the_key(HttpStatusCode? status)
    {
        var keys = new List<string>();
        var proxy = new Answering(request =>
        {
            keys.Add(request.Headers.GetValues("Idempotency-Key").Single());
            return status is { } code ? new HttpResponseMessage(code) { Content = new StringContent("<html>") } : throw new HttpRequestException("Kabel ab");
        });
        using var client = new SetzereiClient(new Uri("https://etiketten.example"), new SetzereiClientOptions { Program = "Plakette", Handler = proxy, ApiKey = "stz_x", Time = new QuickTime(TimeProvider.System) });
        var open = await Assert.ThrowsAsync<PrintUnansweredException>(() => client.Printing.PrintAsync(new PrintOrder { Template = "a" }));
        Assert.Equal((status, 3, 1), (open.StatusCode, keys.Count, keys.Distinct().Count()));
        Assert.Equal(keys[0], open.PrintKey);
        Assert.Equal("beleg-7", (await Assert.ThrowsAsync<PrintUnansweredException>(() => client.Printing.PrintAsync(new PrintOrder { Template = "a" }, "beleg-7"))).PrintKey);
    }

    [Fact]
    public async Task A_refusal_is_not_repeated_and_names_the_key()
    {
        var refusing = new Answering(_ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("""{"error":{"code":"SET-1003","key":"common.invalid","message":"Eingaben prüfen"}}""") });
        using var client = new SetzereiClient(new Uri("https://etiketten.example"), new SetzereiClientOptions { Program = "Plakette", Handler = refusing, ApiKey = "stz_x" });
        var refused = await Assert.ThrowsAsync<SetzereiException>(() => client.Printing.PrintAsync(new PrintOrder { Template = "a" }, "beleg-8"));
        Assert.Equal(("SET-1003", "beleg-8", 1), (refused.Code, refused.PrintKey, refusing.Seen.Count));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.UnprocessableEntity, false)]
    public async Task A_refusal_after_a_lost_answer_leaves_the_outcome_open_unless_the_server_judged_the_job(HttpStatusCode then, bool open)
    {
        var first = true;
        var server = new Answering(_ =>
        {
            if (!first) return new HttpResponseMessage(then) { Content = new StringContent("""{"error":{"code":"SET-9999","key":"common.x","message":"Nein"}}""") };
            first = false;
            throw new HttpRequestException("Kabel ab");
        });
        using var client = new SetzereiClient(new Uri("https://etiketten.example"), new SetzereiClientOptions { Program = "Plakette", Handler = server, ApiKey = "stz_x", Time = new QuickTime(TimeProvider.System) });
        var error = await Assert.ThrowsAnyAsync<Exception>(() => client.Printing.PrintAsync(new PrintOrder { Template = "a" }, "beleg-9"));
        if (open) Assert.Equal(("beleg-9", "SET-9999"), (Assert.IsType<PrintUnansweredException>(error).PrintKey, Assert.IsType<SetzereiException>(error.InnerException).Code));
        else Assert.Equal("beleg-9", Assert.IsType<SetzereiException>(error).PrintKey);
    }

    [Fact]
    public async Task Unknown_values_of_a_newer_server_do_not_break_a_program()
    {
        var newer = new Answering(_ => new HttpResponseMessage
        {
            Content = new StringContent("""{"id":"j1","state":"teleported","printer":{"id":"p1","name":"Lager","mood":"good"},"labels":1,"createdAt":"2030-01-01T00:00:00.000Z","changedAt":"2030-01-01T00:00:00.000Z"}"""),
        });
        using var client = new SetzereiClient(new Uri("https://etiketten.example"), new SetzereiClientOptions { Program = "Plakette", Handler = newer, ApiKey = "stz_x" });
        var job = await client.Printing.PrintAsync(new PrintOrder { Template = "a" });
        Assert.Equal((PrintJobState.Unknown, false), (job.State, job.Finished));
    }

    private static SetzereiClient Connect(SetzereiFixture server, ISetzereiTokenStore? store = null, Wire? wire = null, Func<SetzereiClientOptions, SetzereiClientOptions>? options = null)
    {
        var plain = new SetzereiClientOptions { Program = "Plakette", Version = "1.6.0", Device = "PC-17", Language = "de", Tokens = store, Handler = wire ?? new Wire(server), Time = new QuickTime(server.Time) };
        return new SetzereiClient(new Uri("http://localhost"), options?.Invoke(plain) ?? plain);
    }

    private static Task<PrincipalRef?> SignInAsync(SetzereiClient program, SetzereiFixture server, string user) => program.SignInAsync(async prompt =>
    {
        Assert.EndsWith(prompt.Code, prompt.Link.ToString(), StringComparison.Ordinal);
        var browser = await server.SignInAsync(user);
        await browser.PostAsync($"/client/requests/{prompt.Code}/approve").Ok();
    });

    /// <summary>Anmeldung wie in einem Tresor, den zwei Prozesse teilen.</summary>
    private sealed class Store : ISetzereiTokenStore
    {
        public SetzereiTokens? Tokens { get; private set; }

        public int Saved { get; private set; }

        public Task<SetzereiTokens?> LoadAsync(CancellationToken ct) => Task.FromResult(Tokens);

        public Task SaveAsync(SetzereiTokens tokens, CancellationToken ct)
        {
            (Tokens, Saved) = (tokens, Saved + 1);
            return Task.CompletedTask;
        }

        public Task ClearAsync(CancellationToken ct)
        {
            Tokens = null;
            return Task.CompletedTask;
        }
    }

    /// <summary>Leitung zum Testserver, die auf Wunsch stört.</summary>
    private sealed class Wire(SetzereiFixture server) : DelegatingHandler(server.App.GetTestServer().CreateHandler())
    {
        public ConcurrentQueue<string> Requests { get; } = [];

        /// <summary>So viele Anfragen kommen nicht an.</summary>
        public int Broken { get; set; }

        /// <summary>Die nächste Antwort auf diesen Pfad geht verloren.</summary>
        public string? LoseAnswerOf { get; set; }

        /// <summary>Statt abzubrechen, antwortet ein Proxy davor mit diesem Status.</summary>
        public HttpStatusCode? GivesUp { get; set; }

        public List<string> PrintQueries { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.EndsWith("/print/jobs", StringComparison.Ordinal)) PrintQueries.Add(request.RequestUri.Query);
            if (Broken > 0)
            {
                Broken--;
                throw new HttpRequestException("Kabel ab");
            }
            var answer = await base.SendAsync(request, cancellationToken);
            if (LoseAnswerOf is not { } path || !request.RequestUri.AbsolutePath.EndsWith(path, StringComparison.Ordinal)) return answer;
            LoseAnswerOf = null;
            answer.Dispose();
            if (GivesUp is { } status) return new HttpResponseMessage(status) { Content = new StringContent("<html>Gateway</html>") };
            throw new HttpRequestException("Kabel ab");
        }
    }

    /// <summary>Antwortet ohne Server; ohne Funktion nie.</summary>
    private sealed class Answering(Func<HttpRequestMessage, HttpResponseMessage>? answer) : HttpMessageHandler
    {
        public List<string> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add(request.RequestUri!.ToString());
            if (answer is null) await Task.Delay(Timeout.Infinite, cancellationToken);
            return answer!(request);
        }
    }

    /// <summary>Uhr des Servers, aber Wartezeiten vergehen sofort.</summary>
    private sealed class QuickTime(TimeProvider clock) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => base.CreateTimer(callback, state, dueTime > TimeSpan.Zero ? TimeSpan.FromMilliseconds(20) : dueTime, period);
    }
}
