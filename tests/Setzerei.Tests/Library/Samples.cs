// SPDX-License-Identifier: MIT
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Plakette.Core.Data;
using Plakette.Core.Format;
using Plakette.Core.Model;
using Setzerei.Core;
using Setzerei.Core.Library;
using Setzerei.Core.Security;
using SkiaSharp;

namespace Setzerei.Tests.Library;

/// <summary>Vorlagen, Bilder und kurze Wege zu den Diensten der Ablage für Tests.</summary>
internal static class Samples
{
    /// <summary>Vorlage mit einem Text und der Eingabe „Artikel“.</summary>
    public static byte[] Template(string text = "Artikel {Artikel}", Action<LabelDefinition>? change = null, double width = 60, double height = 30)
    {
        var label = new LabelDefinition { Name = "Etikett", Setup = new LabelSetup { WidthMm = width, HeightMm = height, Dpi = 203 } };
        label.Variables.Add(new PromptVariable { Name = "Artikel", Prompt = "Artikelnummer", DefaultValue = "4711" });
        Add(label, new TextItem { Name = "Titel", Content = text, X = 2, Y = 2 });
        change?.Invoke(label);
        return Bytes(new LabelDocument { Labels = [label] });
    }

    public static byte[] Bytes(LabelDocument document) => Encoding.UTF8.GetBytes(LabelFile.Serialize(document));

    public static void Add(LabelDefinition label, LabelItem item)
    {
        item.Id = $"item-{label.Pages[0].Items.Count + 1}"; // fest, damit gleiche Vorlagen gleiche Bytes haben
        label.Pages[0].Items.Add(item);
    }

    /// <summary>Einfarbiges PNG.</summary>
    public static byte[] Png(SKColor? color = null, int width = 40, int height = 20)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color ?? SKColors.Black);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>Lädt eine Datei hoch und liefert ihre Einzelheiten.</summary>
    public static async Task<FileDetail> PutAsync(this SetzereiFixture server, string path, byte[] content, IAccess? access = null, UploadConflict conflict = UploadConflict.Error, string? comment = null)
    {
        var slash = path.LastIndexOf('/');
        return (await server.Files().UploadAsync(access ?? server.System, new UploadInput { Path = slash < 0 ? null : path[..slash], Name = path[(slash + 1)..], Content = content, Conflict = conflict, Comment = comment })).File;
    }

    public static FileService Files(this SetzereiFixture server) => server.Get<FileService>();

    public static FolderService Folders(this SetzereiFixture server) => server.Get<FolderService>();

    /// <summary>Kennung eines Ordners nach Pfad; legt ihn an, wenn er fehlt.</summary>
    public static async Task<string> FolderAsync(this SetzereiFixture server, string path)
    {
        string? parent = null;
        foreach (var name in path.Split('/'))
        {
            var tree = await server.Folders().TreeAsync(server.System);
            parent = tree.Items.FirstOrDefault(f => f.ParentId == parent && f.Name == name)?.Id ?? (await server.Folders().CreateAsync(server.System, new FolderInput { ParentId = parent, Name = name })).Id;
        }
        return parent!;
    }

    /// <summary>
    /// Konto mit Ordnerrechten: <paramref name="standard"/> gilt überall, <paramref name="exceptions"/> je Ordner.
    /// </summary>
    public static async Task<IAccess> AccessAsync(this SetzereiFixture server, FolderRight[] standard, params (string FolderId, FolderRight[] Rights)[] exceptions)
    {
        var (_, access) = await server.AccountAsync(standard, [], exceptions);
        return access;
    }

    /// <summary>Wie <see cref="AccessAsync"/>, mit allgemeinen Rechten und Anmeldename.</summary>
    public static async Task<(string UserName, IAccess Access)> AccountAsync(this SetzereiFixture server, FolderRight[] standard, string[] permissions, params (string FolderId, FolderRight[] Rights)[] exceptions)
    {
        var name = "u" + Guid.NewGuid().ToString("N")[..10];
        var role = await server.Get<RoleService>().CreateAsync(server.System, new RoleInput
        {
            Name = $"Rolle {name}", Permissions = new Optional<IReadOnlyList<string>>(permissions, true),
            FolderRights = new RoleTree<FolderRight>(standard, [.. exceptions.Select(e => new RoleOverride<FolderRight>(e.FolderId, null, e.Rights))]),
        });
        var user = await server.Get<UserService>().CreateAsync(server.System, new UserCreate { UserName = name, DisplayName = $"Name {name}", Password = SetzereiFixture.Password, PasswordChangeRequired = false, RoleIds = [role.Id] });
        return (name, (await server.Get<IAccessFactory>().ForUserAsync(user.Id))!);
    }

    public static readonly FolderRight[] Reader = [FolderRight.See, FolderRight.Read, FolderRight.Print];
    public static readonly FolderRight[] Editor = [FolderRight.See, FolderRight.Read, FolderRight.Print, FolderRight.ReadDrafts, FolderRight.Write, FolderRight.Delete];
    public static readonly FolderRight[] Manager = [.. Editor, FolderRight.Manage];
}
