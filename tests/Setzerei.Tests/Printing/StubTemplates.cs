// SPDX-License-Identifier: MIT
using Plakette.Core.Data;
using Plakette.Core.Model;

namespace Setzerei.Tests.Printing;

/// <summary>Vorlagen für Tests, im Speicher gebaut.</summary>
internal static class StubTemplates
{
    /// <summary>Ein Pflichtfeld, sonst nichts: ein kleines, schnelles Etikett.</summary>
    public static LabelDocument Simple() => Document(50, 25, [new PromptVariable { Name = "Artikel", Prompt = "Artikelnummer", Required = true, MaxLength = 13, Allowed = AllowedCharacters.Digits }],
        new TextItem { X = 3, Y = 3, Content = "Artikel {Artikel}", FontHeightMm = 4 },
        new BarcodeItem { X = 3, Y = 9, Content = "{Artikel}", HeightMm = 8 });

    /// <summary>Zähler mit abfragbarem Startwert.</summary>
    public static LabelDocument Counter() => Document(50, 25, [new CounterVariable { Name = "Nummer", Start = 1, Digits = 4, PromptForStart = true }],
        new TextItem { X = 3, Y = 3, Content = "Nr {Nummer}", FontHeightMm = 6 });

    /// <summary>Zähler, der von Auftrag zu Auftrag weiterläuft.</summary>
    public static LabelDocument Remembering() => Document(50, 25, [new CounterVariable { Name = "Nummer", Start = 1, Digits = 4, RememberLastValue = true }],
        new TextItem { X = 3, Y = 3, Content = "Nr {Nummer}", FontHeightMm = 6 });

    /// <summary>Gemeinsame Seriennummer aller Vorlagen.</summary>
    public static LabelDocument Serial() => Document(80, 40,
    [
        new PromptVariable { Name = "Typ", Prompt = "Gerätetyp", Required = true, Choices = ["PX-200", "PX-400", "PX-800"], ChoicesOnly = true, DefaultValue = "PX-200", PromptOrder = 1 },
        new PromptVariable { Name = "Spannung", Prompt = "Nennspannung", DataType = InputDataType.Integer, DefaultValue = "230", Minimum = "12", Maximum = "400", Suffix = " V", PromptOrder = 2 },
        new GlobalVariableReference { Name = "SN", GlobalName = "Seriennummer" },
    ],
        new RectangleItem { X = 1, Y = 1, WidthMm = 78, HeightMm = 38, ThicknessMm = 0.4 },
        new TextItem { X = 4, Y = 4, Content = "Muster Maschinenbau", FontHeightMm = 4, Font = TextFont.Graphic, Bold = true },
        new TextItem { X = 4, Y = 11, Content = "Typ {Typ}   {Spannung}", FontHeightMm = 4 },
        new TextItem { X = 4, Y = 18, Content = "S/N {SN}", FontHeightMm = 4 },
        new BarcodeItem { X = 4, Y = 25, Content = "{SN}", HeightMm = 8 },
        new BarcodeItem { X = 58, Y = 12, Symbology = Symbology.QrCode, Content = "{Typ};{SN}", ModuleWidthDots = 5 });

    /// <summary>Versandaufkleber mit vielen Feldern.</summary>
    public static LabelDocument Parcel() => Document(100, 150,
    [
        new PromptVariable { Name = "Empfaenger", Prompt = "Empfänger", Required = true, MaxLength = 40, DefaultValue = "Gartenhof Sommer GmbH", PromptOrder = 1 },
        new PromptVariable { Name = "Strasse", Prompt = "Straße und Hausnummer", Required = true, MaxLength = 40, DefaultValue = "Lindenweg 12", PromptOrder = 2 },
        new PromptVariable { Name = "Ort", Prompt = "PLZ und Ort", Required = true, MaxLength = 40, DefaultValue = "99999 Musterstadt", PromptOrder = 3 },
        new PromptVariable { Name = "Sendung", Prompt = "Sendungsnummer", Description = "Zwölf Ziffern vom Lieferschein", Required = true, MaxLength = 12, FixedLength = true, Allowed = AllowedCharacters.Digits, DefaultValue = "340012345678", PromptOrder = 4 },
        new PromptVariable { Name = "Gewicht", Prompt = "Gewicht", DataType = InputDataType.Number, Minimum = "0", Maximum = "70", Suffix = " kg", DefaultValue = "4", PromptOrder = 5 },
        new PromptVariable { Name = "Versandtag", Prompt = "Versandtag", DataType = InputDataType.Date, DefaultValue = "", PromptOrder = 6 },
        new PromptVariable { Name = "Hinweis", Prompt = "Hinweis für den Zusteller", MaxLength = 120, Multiline = new MultilineSettings { Lines = 3, LineLength = 40 }, PromptOrder = 7 },
        new CounterVariable { Name = "Paket", Start = 1 },
        new SpecialVariable { Name = "Pakete", Value = SpecialValue.Quantity },
    ],
        new TextItem { X = 5, Y = 5, Content = "Absender: Muster Versand, Hafenstraße 1, 99999 Musterstadt", FontHeightMm = 2.6 },
        new LineItem { X = 5, Y = 10, LengthMm = 90, ThicknessMm = 0.4 },
        new TextItem { X = 5, Y = 14, Content = "{Empfaenger}", FontHeightMm = 6, Font = TextFont.Graphic, Bold = true },
        new TextItem { X = 5, Y = 24, Content = "{Strasse}", FontHeightMm = 6, Font = TextFont.Graphic },
        new TextItem { X = 5, Y = 34, Content = "{Ort}", FontHeightMm = 6, Font = TextFont.Graphic },
        new LineItem { X = 5, Y = 46, LengthMm = 90, ThicknessMm = 0.4 },
        new TextItem { X = 5, Y = 50, Content = "Paket {Paket} von {Pakete}", FontHeightMm = 5 },
        new TextItem { X = 62, Y = 50, Content = "{Gewicht}", FontHeightMm = 5 },
        new TextItem { X = 5, Y = 60, Content = "{Hinweis}", FontHeightMm = 4, MaxLines = 3 },
        new BarcodeItem { X = 10, Y = 90, Content = "{Sendung}", HeightMm = 30, ModuleWidthDots = 4 });

    /// <summary>Regalplatz mit Auswahl der Zone.</summary>
    public static LabelDocument Shelf() => Document(100, 50,
    [
        new PromptVariable { Name = "Zone", Prompt = "Lagerzone", Required = true, Choices = ["A Wareneingang", "B Hochregal", "C Kühllager"], ChoicesOnly = true, DefaultValue = "B Hochregal", PromptOrder = 1 },
        new CounterVariable { Name = "Platz", Description = "Nummer des ersten Platzes", Start = 1, Digits = 3, PromptForStart = true },
    ],
        new TextItem { X = 5, Y = 5, Content = "{Zone}", FontHeightMm = 7, Font = TextFont.Graphic, Bold = true },
        new TextItem { X = 5, Y = 17, Content = "Platz {Platz}", FontHeightMm = 6 },
        new BarcodeItem { X = 5, Y = 28, Content = "LP{Platz}", HeightMm = 14, ModuleWidthDots = 3 });

    /// <summary>Ein Dokument mit einem Etikett.</summary>
    public static LabelDocument Document(double width, double height, IEnumerable<Variable> variables, params LabelItem[] items)
    {
        var document = new LabelDocument { Setup = new LabelSetup { WidthMm = width, HeightMm = height, Dpi = 203 } };
        document.Variables.AddRange(variables);
        document.Items.AddRange(items);
        return document;
    }
}
