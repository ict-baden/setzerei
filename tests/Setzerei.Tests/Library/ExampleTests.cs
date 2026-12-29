// SPDX-License-Identifier: MIT
using System.Net;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Library;

/// <summary>Beispielvorlage: gültig und druckbar in jeder Sprache, angelegt mit denselben Rechten wie ein Hochladen.</summary>
public sealed class ExampleTests
{
    [DbTheory]
    public async Task Example_is_a_printable_template_in_every_language(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var folder = (string)(await admin.PostAsync("/library/folders", new { name = "Muster" }).Ok(HttpStatusCode.Created))["id"]!;
        foreach (var language in ProductInfo.Languages)
        {
            var made = await admin.PostAsync("/library/files/example", new { folder, language }).Ok(HttpStatusCode.Created);
            var file = made["file"]!;
            Assert.Equal((folder, "template"), ((string)file["folderId"]!, (string)file["kind"]!));
            Assert.True(file["issues"]!.AsArray().Count == 0, language + ": " + file["issues"]!.ToJsonString());
            Assert.Null(file["actions"]!["print"]);
            var form = await admin.GetAsync("/print/form?template=" + (string)file["id"]!).Ok();
            Assert.Equal(2, form["fields"]!.AsArray().Count);
            Assert.True((await admin.GetAsync($"/library/files/{(string)file["id"]!}/preview").Ok()).Bytes.Length > 500);
        }
        // ein zweites bekommt eine Nummer, und unbekannte Sprachen werden Englisch
        var english = (string)(await admin.PostAsync("/library/files/example", new { language = "xx" }).Ok(HttpStatusCode.Created))["file"]!["name"]!;
        Assert.Equal("Example label.plakette", english);
        Assert.NotEqual(english, (string)(await admin.PostAsync("/library/files/example", new { }).Ok(HttpStatusCode.Created))["file"]!["name"]!);
        Assert.Contains("Example label", (await admin.GetAsync("/audit?filter.area=library").Ok()).Text);
    }

    [DbTheory]
    public async Task Example_needs_the_right_to_write(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        await (await server.SignInWithAsync(Permissions.PrintSubmit)).PostAsync("/library/files/example", new { }).Fails(CommonErrors.NotFound);
        Assert.Equal(0, (int)(await (await server.SignInAsync()).GetAsync("/library/files?deep=true").Ok())["total"]!);
    }
}
