// SPDX-License-Identifier: MIT
using System.Text;
using Plakette.Core.Data;
using Plakette.Core.Format;
using Plakette.Core.Model;

namespace Setzerei.Core.Library;

/// <summary>
/// Kleine Beispielvorlage, mit der sich der erste Druck ausprobieren lässt, bevor jemand mit Plakette eine eigene gestaltet hat: zwei Felder und ein
/// Strichcode auf 50 × 25 mm. Ihre Texte stehen in der Sprache dessen, der sie anlegt; danach ist sie eine Vorlage wie jede andere.
/// </summary>
public static class LibraryExample
{
    /// <summary>Dateiname in dieser Sprache.</summary>
    /// <param name="texts">Texte.</param>
    /// <param name="language">Sprache.</param>
    public static string Name(ITexts texts, string language) => texts.Get(language, "library.example.name") + ".plakette";

    /// <summary>Inhalt der Vorlage in dieser Sprache.</summary>
    /// <param name="texts">Texte.</param>
    /// <param name="language">Sprache.</param>
    public static byte[] Create(ITexts texts, string language)
    {
        // Beschriftung und Variable: Ein Variablenname enthält keine Leerzeichen, die Frage beim Drucken darf es.
        var (articleText, nameText) = (Text("number"), Text("text"));
        var (article, name) = (Variable(articleText), Variable(nameText));
        var label = new LabelDefinition { Name = Text("name"), Setup = new LabelSetup { WidthMm = 50, HeightMm = 25, Dpi = 203 } };
        label.Variables.Add(new PromptVariable { Name = name, Prompt = nameText, DefaultValue = Text("textValue") });
        label.Variables.Add(new PromptVariable { Name = article, Prompt = articleText, DefaultValue = "10042", Required = true });
        label.Pages[0].Items.Add(new TextItem { Id = "item-1", Name = nameText, X = 2, Y = 2, Content = $"{{{name}}}", FontHeightMm = 4, BoxWidthMm = 46, AutoFit = TextAutoFit.FontSize, AutoFitMinFontMm = 1.5 });
        label.Pages[0].Items.Add(new TextItem { Id = "item-2", Name = articleText, X = 2, Y = 7.5, Content = $"{Template.Escape(articleText)} {{{article}}}", FontHeightMm = 3, BoxWidthMm = 46, AutoFit = TextAutoFit.FontSize, AutoFitMinFontMm = 1.5 });
        label.Pages[0].Items.Add(new BarcodeItem { Id = "item-3", Name = "Code 128", X = 2.5, Y = 12, Content = $"{{{article}}}", HeightMm = 8, ModuleWidthDots = 2, Symbology = Symbology.Code128 });
        return Encoding.UTF8.GetBytes(LabelFile.Serialize(new LabelDocument { Labels = [label] }));

        string Text(string key) => texts.Get(language, $"library.example.{key}");
        static string Variable(string text) => string.Concat(text.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
    }
}
