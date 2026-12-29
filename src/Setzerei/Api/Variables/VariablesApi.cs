// SPDX-License-Identifier: MIT
using Microsoft.AspNetCore.Http.HttpResults;
using Setzerei.Core;
using Setzerei.Core.Security;
using Setzerei.Core.Variables;

namespace Setzerei.Api;

/// <summary>Globale Variablen, Datenverbindungen, Ersetzungen.</summary>
internal sealed class VariablesApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        MapVariables(api.MapGroup("/variables").WithTags("Global variables").Require(Permissions.VariablesManage));
        MapConnections(api.MapGroup("/connections").WithTags("Data connections").Require(Permissions.VariablesConnections));
        MapReplacements(api.MapGroup("/replacements").WithTags("Replacements").Require(Permissions.VariablesReplacements));
    }

    private static void MapVariables(RouteGroupBuilder variables)
    {
        variables.MapGet("", (IAccess access, GlobalVariableService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct))
            .Require(Permissions.VariablesView, Permissions.ClientConnect).WithSummary("List global variables");
        variables.MapGet("/{id}", async (string id, HttpContext context, IAccess access, GlobalVariableService service, CancellationToken ct) =>
        {
            var variable = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, variable, variable.Version);
        }).Require(Permissions.VariablesView, Permissions.ClientConnect).WithSummary("Get a global variable by id or name");
        variables.MapPost("", async (VariableInput input, HttpContext context, IAccess access, GlobalVariableService service, CancellationToken ct) =>
        {
            var variable = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/variables/{variable.Id}", variable, variable.Version);
        }).WithSummary("Create a global variable");
        variables.MapPatch("/{id}", async (string id, VariableInput input, HttpContext context, IAccess access, GlobalVariableService service, CancellationToken ct) =>
        {
            var variable = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, variable, variable.Version);
        }).WithSummary("Change the rules of a global variable");
        variables.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, GlobalVariableService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a global variable");
        variables.MapPut("/{id}/value", async (string id, VariableValue input, HttpContext context, IAccess access, GlobalVariableService service, CancellationToken ct) =>
        {
            var variable = await service.SetValueAsync(access, id, input, ct);
            return Versions.Ok(context, variable, variable.Version);
        }).WithSummary("Set the current value; optionally only if it still is the expected one");
        variables.MapGet("/{id}/values", (string id, IAccess access, GlobalVariableService service, ListRequest list, CancellationToken ct) => service.HistoryAsync(access, id, list.Query, ct))
            .Require(Permissions.VariablesView).WithSummary("History of the value, newest first");
        variables.MapPost("/draw", async (DrawRequest input, IAccess access, GlobalVariableService service, CancellationToken ct) => new ItemList<DrawnVariable>(await service.DrawAsync(access, input, ct)))
            .Require(Permissions.VariablesManage, Permissions.PrintSubmit, Permissions.ClientPrint).WithSummary("Draw the next numbers of one or more counters; they are never given out again");
        variables.MapPost("/bulk", (BulkRequest input, IAccess access, GlobalVariableService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).WithSummary("Delete several global variables");
        variables.MapPost("/usage", (IdList input, IAccess access, GlobalVariableService service, CancellationToken ct) => service.UsageAsync(access, input.Checked(), ct))
            .Require(Permissions.VariablesView).WithSummary("Templates that use these variables");
        variables.MapGet("/export", async (string[]? id, HttpContext context, IAccess access, GlobalVariableService service, CancellationToken ct) =>
        {
            var file = await service.ExportAsync(access, id is { Length: > 0 } ? id : null, ct);
            ExportStream.SetAttachment(context, "global-variables.json");
            return TypedResults.Bytes(file, "application/json");
        }).Require(Permissions.VariablesView).WithSummary("Export global variables as a file for Plakette");
        variables.MapPost("/import", ImportAsync).LargeBody().WithSummary("Import a file of global variables from Plakette; previews unless preview=false");
    }

    private static async Task<ImportResult> ImportAsync(HttpContext context, IAccess access, GlobalVariableService service, CancellationToken ct, bool preview = true, bool overwrite = false, bool keepValues = true)
    {
        const int max = 8 * 1024 * 1024;
        if (context.Request.ContentLength > max) throw CommonErrors.TooLarge.With(("max", max));
        using var file = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await context.Request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (file.Length + read > max) throw CommonErrors.TooLarge.With(("max", max));
            file.Write(buffer, 0, read);
        }
        return await service.ImportAsync(access, file.ToArray(), new ImportOptions { Preview = preview, Overwrite = overwrite, KeepValues = keepValues }, ct);
    }

    private static void MapConnections(RouteGroupBuilder connections)
    {
        connections.MapGet("", (IAccess access, ConnectionService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct))
            .Require(Permissions.VariablesView, Permissions.ClientConnect).WithSummary("List data connections; targets only with the right to manage them");
        connections.MapGet("/kinds", () => new ItemList<ConnectionKindInfo>(ConnectionService.Kinds)).WithSummary("Kinds of data connections this server offers");
        connections.MapGet("/{id}", async (string id, HttpContext context, IAccess access, ConnectionService service, CancellationToken ct) =>
        {
            var connection = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, connection, connection.Version);
        }).Require(Permissions.VariablesView, Permissions.ClientConnect).WithSummary("Get a data connection");
        connections.MapPost("", async (ConnectionInput input, HttpContext context, IAccess access, ConnectionService service, CancellationToken ct) =>
        {
            var connection = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/connections/{connection.Id}", connection, connection.Version);
        }).WithSummary("Create a data connection");
        connections.MapPatch("/{id}", async (string id, ConnectionInput input, HttpContext context, IAccess access, ConnectionService service, CancellationToken ct) =>
        {
            var connection = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, connection, connection.Version);
        }).WithSummary("Change a data connection");
        connections.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, ConnectionService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a data connection");
        connections.MapPost("/bulk", (BulkRequest input, IAccess access, ConnectionService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).WithSummary("Enable, disable or delete several data connections");
        connections.MapPost("/usage", (IdList input, IAccess access, ConnectionService service, CancellationToken ct) => service.UsageAsync(access, input.Checked(), ct))
            .Require(Permissions.VariablesView).WithSummary("Templates that use these connections");
        connections.MapPost("/test", (ConnectionTestRequest input, IAccess access, ConnectionService service, CancellationToken ct) => service.TestAsync(access, input, ct))
            .WithSummary("Try a stored or edited connection");
        connections.MapGet("/{id}/tables", async (string id, IAccess access, ConnectionService service, CancellationToken ct) => new ItemList<ConnectionTable>(await service.TablesAsync(access, id, ct)))
            .WithSummary("Tables or sheets");
        connections.MapGet("/{id}/columns", async (string id, string? table, IAccess access, ConnectionService service, CancellationToken ct) => new ItemList<ConnectionColumn>(await service.ColumnsAsync(access, id, table, ct)))
            .WithSummary("Columns of a table");
        connections.MapGet("/{id}/sample", (string id, string? table, int? limit, IAccess access, ConnectionService service, CancellationToken ct) => service.SampleAsync(access, id, table, limit ?? 20, ct))
            .WithSummary("First rows of a table");
    }

    private static void MapReplacements(RouteGroupBuilder replacements)
    {
        replacements.MapGet("", (IAccess access, ReplacementService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct))
            .Require(Permissions.VariablesView).WithSummary("List replacement tables");
        replacements.MapGet("/{id}", async (string id, HttpContext context, IAccess access, ReplacementService service, CancellationToken ct) =>
        {
            var table = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, table, table.Version);
        }).Require(Permissions.VariablesView).WithSummary("Get a replacement table; texts of connection replacements are never returned");
        replacements.MapPost("", async (ReplacementInput input, HttpContext context, IAccess access, ReplacementService service, CancellationToken ct) =>
        {
            var table = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/replacements/{table.Id}", table, table.Version);
        }).WithSummary("Create a replacement table");
        replacements.MapPatch("/{id}", async (string id, ReplacementInput input, HttpContext context, IAccess access, ReplacementService service, CancellationToken ct) =>
        {
            var table = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, table, table.Version);
        }).WithSummary("Change a replacement table");
        replacements.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, ReplacementService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a replacement table");
        replacements.MapPost("/bulk", (BulkRequest input, IAccess access, ReplacementService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).WithSummary("Delete several replacement tables");
        replacements.MapPost("/usage", (IdList input, IAccess access, ReplacementService service, CancellationToken ct) => service.UsageAsync(access, input.Checked(), ct))
            .Require(Permissions.VariablesView).WithSummary("Automations that use these replacement tables");
        replacements.MapPost("/{id}/test", (string id, ReplacementTrial input, IAccess access, ReplacementService service, CancellationToken ct) => service.TestAsync(access, id, input.Value, ct))
            .WithSummary("Try a replacement table on a value");
    }
}

/// <summary>Wert zum Ausprobieren.</summary>
internal sealed record ReplacementTrial(string? Value);
