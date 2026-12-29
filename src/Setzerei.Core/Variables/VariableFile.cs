// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json;
using Plakette.Core.Data;

namespace Setzerei.Core.Variables;

/// <summary>Wie eine Datei übernommen wird.</summary>
public sealed record ImportOptions
{
    /// <summary>Nur zeigen, was geschähe.</summary>
    public bool Preview { get; init; } = true;

    /// <summary>Vorhandene Variablen mit gleichem Namen ändern; sonst bleiben sie unberührt.</summary>
    public bool Overwrite { get; init; }

    /// <summary>Bei vorhandenen Variablen den Stand des Servers behalten, damit Zähler nicht zurückspringen.</summary>
    public bool KeepValues { get; init; } = true;
}

/// <summary>Ergebnis je Eintrag der Datei.</summary>
/// <param name="Name">Name.</param>
/// <param name="Kind">Art.</param>
/// <param name="Action"><c>create</c>, <c>update</c>, <c>unchanged</c>, <c>skip</c> (gibt es schon) oder <c>invalid</c>.</param>
/// <param name="OldValue">Wert auf dem Server.</param>
/// <param name="NewValue">Wert danach.</param>
/// <param name="Errors">Was an dem Eintrag nicht stimmt.</param>
public sealed record ImportEntry(string Name, GlobalVariableKind Kind, string Action, string? OldValue, string NewValue, IReadOnlyDictionary<string, IReadOnlyList<FieldError>>? Errors);

/// <summary>Ergebnis einer Übernahme.</summary>
public sealed record ImportResult(IReadOnlyList<ImportEntry> Items);

/// <summary>Datei mit globalen Variablen, wie Plakette sie neben seinen Einstellungen ablegt (Fassung 1).</summary>
internal static class VariableFile
{
    /// <summary>So viele Variablen nimmt eine Datei höchstens auf.</summary>
    public const int MaxVariables = 5000;

    public static byte[] Write(IEnumerable<GlobalVariable> variables) =>
        [.. JsonSerializer.SerializeToUtf8Bytes(new Content { FormatVersion = GlobalVariableStore.FormatVersion, Variables = [.. variables] }, GlobalRules.File), (byte)'\n'];

    public static IReadOnlyList<GlobalVariable> Read(byte[] bytes)
    {
        ReadOnlySpan<byte> span = bytes;
        if (span.StartsWith(Encoding.UTF8.Preamble)) span = span[Encoding.UTF8.Preamble.Length..];
        Content? content;
        try
        {
            content = JsonSerializer.Deserialize<Content>(span, GlobalRules.File);
        }
        catch (JsonException ex)
        {
            throw VariablesErrors.FileInvalid.With(("line", ex.LineNumber + 1));
        }
        if (content?.Variables is null) throw VariablesErrors.FileInvalid.With(("line", null));
        if (content.FormatVersion > GlobalVariableStore.FormatVersion) throw VariablesErrors.FileInvalid.ForField("file", "variables.fileTooNew", ("version", content.FormatVersion));
        if (content.Variables.Count > MaxVariables) throw VariablesErrors.FileInvalid.ForField("file", "common.tooMany", ("max", MaxVariables));
        return [.. content.Variables.OfType<GlobalVariable>()];
    }

    private sealed class Content
    {
        public int FormatVersion { get; set; }
        public List<GlobalVariable?>? Variables { get; set; }
    }
}
