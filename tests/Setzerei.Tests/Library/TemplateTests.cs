// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Data;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Library;
using Setzerei.Core.Operations;
using Setzerei.Core.Security;
using SkiaSharp;
using DatabaseKind = Setzerei.Core.Data.DatabaseKind;

namespace Setzerei.Tests.Library;

/// <summary>Vorschau, Vergleich, Angaben zur Vorlage, Schriften und die Schnittstelle nach außen.</summary>
public sealed class TemplateTests
{
    [Fact]
    public async Task Previews_show_values_and_are_cached()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var file = await server.PutAsync("a.plakette", Samples.Template());
        var inspection = server.Get<InspectionService>();
        Task<PreviewImage> Draw(string? value, int? size = null) => inspection.PreviewAsync(server.System, file.Id, null,
            new PreviewRequest { Template = null!, Values = value is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Artikel"] = value } }, size, false);

        var plain = await Draw(null);
        Assert.Equal((480, 240), (plain.Width, plain.Height));
        Assert.NotEqual(plain.Tag, (await Draw("Schraube M8")).Tag);
        Assert.Equal(plain.Tag, (await Draw("4711")).Tag);
        Assert.Equal(200, (await Draw(null, 200)).Width);
        Assert.Same((await Draw(null)).Png, (await Draw(null)).Png);

        // Die Vorschau ändert sich mit der Vorlage.
        await server.Files().SaveAsync(server.System, file.Id, Samples.Template("Neu"), null, null);
        Assert.NotEqual(plain.Tag, (await Draw(null)).Tag);
        await inspection.PreviewAsync(server.System, (await server.PutAsync("x.txt", Samples.Text("x"))).Id, null, null, null, false).Throws(LibraryErrors.NoPreview);
    }

    [Fact]
    public async Task Wrong_values_are_named()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var file = await server.PutAsync("a.plakette", Samples.Template("{Artikel}{Nr}", l =>
        {
            ((PromptVariable)l.Variables[0]).Required = true;
            l.Variables[0].MaxLength = 3;
            l.Variables.Add(new CounterVariable { Name = "Nr", PromptForStart = true });
        }));
        async Task<ApiException> Fail(params (string, string)[] values) => await server.Get<InspectionService>().PreviewAsync(server.System, file.Id, null,
            new PreviewRequest { Template = null!, Values = values.ToDictionary(v => v.Item1, v => v.Item2) }, null, false).Throws(LibraryErrors.TemplateInvalid);
        Assert.Equal("library.valueInvalid", Assert.Single((await Fail(("Artikel", "zu lang"))).Fields!["values.Artikel"]).Key);
        Assert.Equal("library.valueNotANumber", Assert.Single((await Fail(("Artikel", "1"), ("Nr", "x"))).Fields!["values.Nr"]).Key);
    }

    [Fact]
    public async Task Sheets_list_inputs_and_examples()
    {
        await using var server = await SetzereiFixture.StartAsync();
        await server.PutAsync("Test/a.example.json", Samples.Text("""{ "Artikel": "Beispiel" }"""));
        var file = await server.PutAsync("Test/a.plakette", Samples.Template(change: l =>
        {
            l.Variables.Add(new PromptVariable { Name = "Farbe", Choices = ["Rot", "Blau"], ChoicesOnly = true, Required = true });
            l.Variables.Add(new ConstantVariable { Name = "Fest", Value = "x" });
            Samples.Add(l, new ImageItem { Name = "Logo", Path = "fehlt.png", X = 1, Y = 1 });
        }));
        var sheet = await server.Get<InspectionService>().SheetAsync(server.System, file.Id, null);
        Assert.Equal(["Artikel", "Farbe"], sheet.Inputs.Select(i => i.Name));
        Assert.Equal(("Artikelnummer", "4711", "Beispiel"), (sheet.Inputs[0].Label, sheet.Inputs[0].Default, sheet.Inputs[0].Example));
        Assert.True(sheet.Inputs[1] is { Required: true, ChoicesOnly: true, Choices.Count: 2 });
        Assert.Contains(sheet.Issues, i => i.Key == "library.issue.fileMissing");
        Assert.Equal("a.example.json", sheet.ExampleFile);
        Assert.Equal((60d, 30d, 203), (sheet.Labels[0].Width, sheet.Labels[0].Height, sheet.Labels[0].Dpi));
        Assert.Null(file.Issue); // was am Umfeld liegt, steht nicht dauerhaft an der Datei
        // Sobald das Bild da ist, ist der Befund weg.
        await server.PutAsync("Test/fehlt.png", Samples.Png());
        Assert.DoesNotContain((await server.Get<InspectionService>().SheetAsync(server.System, file.Id, null)).Issues, i => i.Key == "library.issue.fileMissing");
    }

    [Fact]
    public async Task Comparison_lists_changes_and_marks_the_difference()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var file = await server.PutAsync("a.plakette", Samples.Template("Alt"));
        await server.Files().SaveAsync(server.System, file.Id, Samples.Template("Neuer Text"), null, null);
        var service = server.Get<InspectionService>();
        var result = await service.CompareAsync(server.System, file.Id, "1.0", null, 0);
        Assert.Equal(("1.0", "1.1", false), (result.From, result.To, result.Same));
        Assert.Contains(result.Changes, c => c.Before?.Contains("Alt", StringComparison.Ordinal) == true && c.After?.Contains("Neuer Text", StringComparison.Ordinal) == true);
        Assert.True(result.Images!.Added > 0);
        using var difference = SKBitmap.Decode(Convert.FromBase64String(result.Images.Difference!));
        Assert.Equal((result.Images.Width, result.Images.Height), (difference.Width, difference.Height));
        var same = await service.CompareAsync(server.System, file.Id, "1.1", "1.1", 0);
        Assert.True(same.Same && same.Changes.Count == 0);
    }

    [Fact]
    public void Comparison_counts_dots_outside_the_smaller_image()
    {
        using var wide = new SKBitmap(300, 20);
        using var high = new SKBitmap(10, 200);
        wide.Erase(SKColors.Black);
        high.Erase(SKColors.Black);
        var images = InspectionService.Compare(wide, high)!;
        Assert.Equal((300, 200, (300L * 20) - 200, (10L * 200) - 200), (images.Width, images.Height, images.Removed, images.Added));
        using var difference = SKBitmap.Decode(Convert.FromBase64String(images.Difference!));
        Assert.Equal((Plakette.Core.Library.LibraryImages.SameColor, Plakette.Core.Library.LibraryImages.RemovedColor, Plakette.Core.Library.LibraryImages.AddedColor, SKColors.White), (difference.GetPixel(5, 5), difference.GetPixel(200, 5), difference.GetPixel(5, 150), difference.GetPixel(200, 150)));
    }

    /// <summary>Jedes Etikett für sich ist klein genug, die gemeinsame Fläche wäre 230 Millionen Punkte groß.</summary>
    [Fact]
    public async Task Comparison_of_a_wide_and_a_long_label_stays_small()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var file = await server.PutAsync("a.plakette", Samples.Template(change: l => l.Setup.Dpi = 600, width: 400, height: 130));
        await server.Files().SaveAsync(server.System, file.Id, Samples.Template(change: l => l.Setup.Dpi = 600, width: 52, height: 1000), null, null);
        var result = await server.Get<InspectionService>().CompareAsync(server.System, file.Id, "1.0", null, 0);
        Assert.Null(result.Images);
        Assert.Equal("library.issue.tooLargeToCompare", result.ImageProblem!.Key);
        Assert.NotEmpty(result.Changes);
    }

    [Fact]
    public async Task Two_files_can_be_compared()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var first = await server.PutAsync("Test/a.plakette", Samples.Template("Alt"));
        var second = await server.PutAsync("Fremd/b.plakette", Samples.Template("Neuer Text"));
        var service = server.Get<InspectionService>();
        var result = await service.CompareAsync(server.System, first.Id, null, null, 0, second.Id);
        Assert.Equal(("1.0", "1.0", false), (result.From, result.To, result.Same));
        Assert.Contains(result.Changes, c => c.After?.Contains("Neuer Text", StringComparison.Ordinal) == true);
        // Die zweite Datei braucht dieselben Rechte wie die erste, und Vorlage passt nur zu Vorlage.
        var access = await server.AccessAsync(Samples.Reader, ((await server.FolderAsync("Fremd")), []));
        await service.CompareAsync(access, first.Id, null, null, 0, second.Id).Throws(CommonErrors.NotFound);
        var image = await server.PutAsync("Test/a.png", Samples.Png());
        await service.CompareAsync(server.System, first.Id, null, null, 0, image.Id).Throws(LibraryErrors.NotATemplate);
    }

    [Fact]
    public async Task Previews_follow_the_language_of_the_server()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var amount = await server.PutAsync("a.plakette", Samples.Template("{Betrag}", l => l.Variables.Add(new PromptVariable
        {
            Name = "Betrag", DefaultValue = "24,90", DataType = InputDataType.Currency,
        })));
        var fixedText = await server.PutAsync("b.plakette", Samples.Template("24,90 €"));
        Task<PreviewImage> Draw(FileDetail file) => server.Get<InspectionService>().PreviewAsync(server.System, file.Id, null, null, null, false);
        await FileTests.SetAsync(server, "operations.general", new { defaultLanguage = "en" });
        var expected = (await Draw(fixedText)).Tag;
        Assert.NotEqual(expected, (await Draw(amount)).Tag);
        await FileTests.SetAsync(server, "operations.general", new { defaultLanguage = "de" });
        Assert.Equal(expected, (await Draw(amount)).Tag);
    }

    [Fact]
    public async Task Rendering_is_limited_in_number()
    {
        await using var server = await SetzereiFixture.StartAsync();
        var renderer = server.Get<PreviewRenderer>();
        var (running, most) = (0, 0);
        var gate = new Lock();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => renderer.RunAsync(server.System.Actor, async ct =>
        {
            lock (gate) most = Math.Max(most, ++running);
            await Task.Delay(20, ct);
            lock (gate) running--;
            return true;
        }, default)));
        Assert.InRange(most, 1, Math.Max(2, Environment.ProcessorCount));
        // Ein Fehler gibt den Platz wieder frei.
        for (var i = 0; i < 40; i++) await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RunAsync<bool>(server.System.Actor, _ => throw new InvalidOperationException(), default));
        Assert.True(await renderer.RunAsync(server.System.Actor, _ => Task.FromResult(true), default));
    }

    [Fact]
    public async Task Fonts_of_the_library_reach_the_server()
    {
        await using var server = await SetzereiFixture.StartAsync();
        await server.PutAsync("Schriften/Test.ttf", FontFile());
        await FileTests.SetAsync(server, "library.fonts", new { folder = "Schriften", substitutions = new[] { "Hausschrift = Arial" } });
        var fonts = server.Get<LibraryFonts>();
        await fonts.SyncAsync(default);
        var overview = await fonts.GetAsync(server.System);
        Assert.Contains(overview.Files, f => f.Name == "Test.ttf");
        var stored = Assert.Single(Directory.GetFiles(server.Get<DataFolder>().Root, "TEST.TTF", SearchOption.AllDirectories));
        Assert.Equal("Arial", overview.Substitutions["Hausschrift"]);
        // Verschwindet die Schrift aus der Ablage, verschwindet sie auch hier.
        await server.Get<TrashService>().DeleteFileAsync(server.System, (await server.Files().FindAsync(server.System, "Schriften/Test.ttf")).Id, null);
        await fonts.SyncAsync(default);
        Assert.False(File.Exists(stored));
    }

    [DbTheory]
    public async Task Api_uploads_downloads_and_guards_versions(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        using var http = new RawClient(server, await server.SignInAsync());
        var (status, body, _) = await http.SendAsync(HttpMethod.Post, "/library/files?path=Test&name=a.plakette&comment=Neu", Samples.Template());
        Assert.Equal(HttpStatusCode.Created, status);
        var file = Json(body)["file"]!;
        var id = (string)file["id"]!;
        Assert.Equal("created", (string)Json(body)["result"]!);

        var (read, content, headers) = await http.SendAsync(HttpMethod.Get, $"/library/files/{id}/content");
        Assert.Equal((HttpStatusCode.OK, "1.0"), (read, headers["X-Setzerei-Revision"]));
        Assert.Equal(Samples.Template(), content);
        Assert.Contains("attachment", headers["Content-Disposition"]);

        var (image, png, imageHeaders) = await http.SendAsync(HttpMethod.Get, $"/library/files/{id}/preview?size=200");
        Assert.Equal((HttpStatusCode.OK, "image/png"), (image, imageHeaders["Content-Type"]));
        Assert.Equal(200, SKBitmap.Decode(png).Width);
        Assert.Equal(HttpStatusCode.NotModified, (await http.SendAsync(HttpMethod.Get, $"/library/files/{id}/preview?size=200", null, ("If-None-Match", imageHeaders["ETag"]))).Status);

        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(HttpMethod.Put, $"/library/files/{id}/content?comment=Zwei", Samples.Template("Zwei"), ("If-Match", $"\"{file["version"]}\""))).Status);
        Assert.Equal((HttpStatusCode)CommonErrors.Changed.Status, (await http.SendAsync(HttpMethod.Put, $"/library/files/{id}/content", Samples.Template("Drei"), ("If-Match", $"\"{file["version"]}\""))).Status);

        var client = await server.SignInAsync();
        Assert.Equal(id, (string)(await client.GetAsync("/library/files/find?path=test/a").Ok())["id"]!);
        Assert.Equal(2, (await client.GetAsync($"/library/files/{id}/revisions").Ok())["items"]!.AsArray().Count);
        await client.GetAsync($"/library/files/{id}/compare?from=1.0").Ok();
        await client.PostAsync($"/library/files/{id}/preview", new { values = new { Artikel = "x" }, size = 100 }).Ok();
        await client.DeleteAsync($"/library/files/{id}").Fails(CommonErrors.VersionRequired);
        var (zip, _, zipHeaders) = await http.SendAsync(HttpMethod.Post, "/library/downloads", System.Text.Encoding.UTF8.GetBytes(SetzereiJson.Write(new { fileIds = new[] { id } })), ("Content-Type", "application/json"));
        Assert.Equal((HttpStatusCode.OK, "application/zip"), (zip, zipHeaders["Content-Type"]));
        await client.PostAsync("/library/delete", new { fileIds = new[] { id } }).Ok();
        var trash = (await client.GetAsync("/library/trash").Ok())["items"]![0]!;
        await client.PostAsync("/library/trash/restore", new { ids = new[] { (string)trash["id"]! }, targetFolderId = (string?)null }).Ok();
        Assert.Equal("a.plakette", (string)(await client.GetAsync($"/library/files/{id}").Ok())["path"]!);
        foreach (var path in new[] { "/library/info", "/library/usage", "/library/fonts", "/library/tags", "/library/folders", "/library/files?deep=true&content=true&q=zwei" }) await client.GetAsync(path).Ok();
    }

    [DbTheory]
    public async Task Changes_are_announced_only_to_those_who_may_see_them(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var (open, hidden) = (await server.FolderAsync("Offen"), await server.FolderAsync("Personal"));
        var (userName, _) = await server.AccountAsync(Samples.Reader, [], (hidden, []));
        using var events = await (await server.SignInAsync(userName)).EventsAsync("library");
        await server.PutAsync("Personal/a.txt", Samples.Text("a"));
        await server.PutAsync("Offen/b.txt", Samples.Text("b"));
        var first = await events.NextAsync("library");
        Assert.Equal(("file", open, "created"), ((string)first["type"]!, (string)first["folderId"]!, (string)first["change"]!));
    }

    [DbTheory]
    public async Task Stored_content_goes_away_with_the_last_reference(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var file = await server.PutAsync("a.txt", Samples.Text("nur hier"));
        await server.Get<TrashService>().DeleteFileAsync(server.System, file.Id, null);
        var store = server.Get<IContentStore>();
        Assert.NotNull(await store.GetAsync(file.ContentSha256));
        await server.Get<TrashService>().EmptyAsync(server.System);
        Assert.Equal(0, (await server.Get<LibraryOverview>().UsageAsync(server.System)).Files);
    }

    private static System.Text.Json.Nodes.JsonNode Json(byte[] body) => System.Text.Json.Nodes.JsonNode.Parse(body)!;

    private static byte[] FontFile()
    {
        using var typeface = SKTypeface.Default;
        using var stream = typeface.OpenStream();
        var bytes = new byte[stream.Length];
        stream.Read(bytes, bytes.Length);
        return bytes;
    }

    /// <summary>Anfragen mit rohem Rumpf und roher Antwort, angemeldet wie der übergebene Browser.</summary>
    private sealed class RawClient(SetzereiFixture server, TestClient signedIn) : IDisposable
    {
        private readonly HttpClient _http = new(Microsoft.AspNetCore.TestHost.HostBuilderTestServerExtensions.GetTestServer(server.App).CreateHandler()) { BaseAddress = new Uri("http://localhost/") };

        public async Task<(HttpStatusCode Status, byte[] Body, IReadOnlyDictionary<string, string> Headers)> SendAsync(HttpMethod method, string path, byte[]? body = null, params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(method, "/api/v1" + path);
            request.Headers.Add("X-Setzerei", "1");
            request.Headers.Add("Cookie", $"setzerei_session={signedIn.SessionKey}");
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(headers.FirstOrDefault(h => h.Name == "Content-Type").Value ?? "application/octet-stream");
            }
            foreach (var (name, value) in headers.Where(h => h.Name != "Content-Type")) request.Headers.TryAddWithoutValidation(name, value);
            using var response = await _http.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsByteArrayAsync(), response.Headers.Concat(response.Content.Headers).ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase));
        }

        public void Dispose() => _http.Dispose();
    }
}
