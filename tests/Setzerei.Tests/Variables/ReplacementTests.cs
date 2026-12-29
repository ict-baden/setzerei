// SPDX-License-Identifier: MIT
using System.Net;
using Setzerei.Core;
using Setzerei.Core.Data;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Tests.Variables;

/// <summary>Ersetzungen für Eingangswerte und Verbindungsangaben.</summary>
public sealed class ReplacementTests
{
    [DbTheory]
    public async Task Values_are_replaced_whole_or_in_part(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var printers = await admin.PostAsync("/replacements", new
        {
            name = "Drucker", purpose = "values", match = "whole", ignoreCase = true,
            entries = new[] { new { search = "LP01", replacement = "Versand 1" }, new { search = "Versand 1", replacement = "falsch" } },
        }).Ok(HttpStatusCode.Created);
        await admin.PostAsync("/replacements", new { name = "Zeichen", purpose = "values", match = "part", ignoreCase = false, entries = new[] { new { search = "ae", replacement = "ä" }, new { search = "ä", replacement = "Ä" } } }).Ok();

        var service = server.Get<IReplacements>();
        Assert.Equal("Versand 1", await service.ApplyAsync("drucker", "lp01"));
        Assert.Equal("LP01-B", await service.ApplyAsync("Drucker", "LP01-B"));
        // Teile: die Einträge wirken nacheinander, jeder auf das Ergebnis davor.
        Assert.Equal("KÄse AE", await service.ApplyAsync("Zeichen", "Kaese AE"));
        await service.ApplyAsync("Gibt es nicht", "x").Throws(VariablesErrors.ReplacementsUnknown);

        var id = (string)printers["id"]!;
        var trial = await admin.PostAsync($"/replacements/{id}/test", new { value = "LP01" }).Ok();
        Assert.Equal(("Versand 1", true), ((string)trial["output"]!, (bool)trial["changed"]!));
        await admin.PatchAsync($"/replacements/{id}", new { enabled = false, version = 1 }).Ok();
        await service.ApplyAsync("Drucker", "LP01").Throws(VariablesErrors.ReplacementsUnknown);
        await admin.PatchAsync($"/replacements/{id}", new { enabled = true, version = 1 }).Fails(CommonErrors.Changed);
        Assert.Equal(["variables.purposeFixed"], (await admin.PatchAsync($"/replacements/{id}", new { purpose = "connections", version = 2 }).Fails(CommonErrors.Invalid)).FieldErrors("purpose"));
        Assert.Contains("variables.duplicateSearch", (await admin.PatchAsync($"/replacements/{id}", new { version = 2, entries = new[] { new { search = "a", replacement = "1" }, new { search = "A", replacement = "2" } } }).Fails(CommonErrors.Invalid)).Text);
        await admin.PostAsync("/replacements/bulk", new { action = "delete", ids = new[] { id } }).Ok();
        Assert.Single((await admin.GetAsync("/replacements").Ok())["items"]!.AsArray());
    }

    [DbTheory]
    public async Task Texts_for_connections_stay_secret(DatabaseKind kind)
    {
        await using var server = await SetzereiFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var created = await admin.PostAsync("/replacements", new { name = "Zugang", purpose = "connections", match = "part", entries = new[] { new { label = "Kennwort Lager", search = "$LAGER", replacement = "Tief-Geheim-7" } } }).Ok();
        Assert.DoesNotContain("Tief-Geheim-7", created.Text);
        Assert.DoesNotContain("$LAGER", created.Text);
        var id = (string)created["id"]!;
        var entry = (string)created["entries"]![0]!["id"]!;
        foreach (var table in new[] { "variables_replacement_entries", "audit_log" })
        {
            var columns = table == "audit_log" ? "COALESCE(changes, '') || COALESCE(details, '')" : "COALESCE(search_text, '') || COALESCE(new_text, '') || COALESCE(secret, '')";
            Assert.All(await server.Db.ReadAsync(r => r.QueryAsync<string>($"SELECT {columns} FROM {table}")), text => Assert.DoesNotContain("Tief-Geheim-7", text));
        }

        // Umbenennen lässt die Texte stehen, ohne sie zu kennen.
        await admin.PatchAsync($"/replacements/{id}", new { version = 1, entries = new[] { new { id = entry, label = "Lager" } } }).Ok();
        var replace = await server.Db.ReadAsync(r => server.Get<ReplacementService>().ForConnectionsAsync(r));
        Assert.Equal("Tief-Geheim-7", replace.Apply("$LAGER"));
        Assert.DoesNotContain("Tief-Geheim-7", replace.Mask("login failed for Tief-Geheim-7"));
        await admin.PostAsync($"/replacements/{id}/test", new { value = "$LAGER" }).Fails(VariablesErrors.ReplacementsSecret);
        await server.Get<IReplacements>().ApplyAsync("Zugang", "$LAGER").Throws(VariablesErrors.ReplacementsUnknown);

        var reader = await server.SignInWithAsync(Permissions.VariablesView);
        Assert.Null((await reader.GetAsync($"/replacements/{id}").Ok())["entries"]);
        await reader.PostAsync("/replacements", new { name = "x" }).Fails(CommonErrors.Forbidden);
    }
}
