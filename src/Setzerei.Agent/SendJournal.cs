// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json;
using Setzerei.Core;
using Setzerei.Core.Computers;
using Setzerei.Core.Printing;

namespace Setzerei.Agent;

/// <summary>
/// Merkt vor dem ersten Byte, dass ein Auftrag gesendet wird, und danach, was daraus wurde. Nach einem Absturz oder Neustart weiß der Agent
/// damit noch, welche Aufträge vielleicht beim Drucker sind, und sendet keinen ein zweites Mal. Druckdaten stehen hier nie.
/// </summary>
internal sealed class SendJournal : IDisposable
{
    private const long CompactAt = 1024 * 1024;

    /// <summary>So viele frühere Läufe stehen im Tagebuch. Kommt der Agent bei keinem von ihnen durch, wartet er am Server wie ein fremder Rechner.</summary>
    private const int MaxBoots = 20;

    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly Dictionary<string, Line> _open;
    private FileStream _file;

    private SendJournal(string path, long epoch, IReadOnlyList<string> boots, Dictionary<string, Line> open)
    {
        _path = path;
        Epoch = epoch;
        Boots = boots;
        _open = open;
        _file = Rewrite();
    }

    /// <summary>Zahl des Starts; jeder Start hat eine höhere als alle vorigen, auch nach dem Zurückspielen des Ordners.</summary>
    public long Epoch { get; }

    /// <summary>Kennungen der Läufe mit diesem Ordner, der jetzige zuerst.</summary>
    public IReadOnlyList<string> Boots { get; }

    /// <summary>Öffnet das Verzeichnis der begonnenen Aufträge und liefert, was der Server noch nicht bestätigt hat.</summary>
    public static (SendJournal Journal, IReadOnlyList<AgentResult> Pending) Open(DataFolder folder, string computer, TimeProvider time, string boot)
    {
        var path = folder.Path(AgentFiles.JournalFile);
        var open = new Dictionary<string, Line>(StringComparer.Ordinal);
        var epoch = 0L;
        IReadOnlyList<string> boots = [];
        foreach (var text in File.Exists(path) ? File.ReadAllLines(path) : [])
        {
            Line? line;
            try
            {
                line = SetzereiJson.Read<Line>(text);
            }
            catch (JsonException)
            {
                continue; // beim Absturz halb geschrieben: Dann war das Schreiben nicht bestätigt und nichts gesendet
            }
            if (line is null) continue;
            epoch = Math.Max(epoch, line.Epoch);
            boots = line.Boots ?? boots;
            if (line.Sending is not null) open[line.Sending] = line;
            else if (line.Result is not null) open[line.Result.Id] = line;
            else if (line.Accepted is not null) open.Remove(line.Accepted);
        }
        var now = time.GetUtcNow();
        foreach (var (id, line) in open.ToList())
        {
            if (line.Result is null) open[id] = new Line { Result = new AgentResult { Id = id, State = AgentStates.Failed, Started = true, At = line.At ?? now, Error = PrintingErrors.ComputerLost.Info(("computer", computer)) } };
        }
        return (new SendJournal(path, Math.Max(epoch + 1, now.ToUnixTimeSeconds()), [boot, .. boots.Where(b => b != boot).Take(MaxBoots)], open), [.. open.Values.Select(l => l.Result!)]);
    }

    /// <summary>Kennung des letzten Laufs mit diesem Ordner, auch während er läuft; <c>null</c>, wenn es noch keinen gab.</summary>
    public static string? LastBoot(DataFolder folder)
    {
        var path = folder.Path(AgentFiles.JournalFile);
        if (!File.Exists(path)) return null;
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        try
        {
            return SetzereiJson.Read<Line>(reader.ReadLine())?.Boots?.FirstOrDefault(); // steht seit dem Start in der ersten Zeile
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Muss gelungen sein, bevor das erste Byte zum Drucker geht. Kehrt erst zurück, wenn es auf dem Datenträger steht.</summary>
    public void Sending(string id, DateTimeOffset at) => Append(id, new Line { Sending = id, At = at });

    /// <summary>Hält das Ergebnis fest, bis der Server es bestätigt.</summary>
    public void Finished(AgentResult result) => Append(result.Id, new Line { Result = result });

    /// <summary>Der Server hat das Ergebnis übernommen.</summary>
    public void Accepted(string id)
    {
        lock (_gate)
        {
            if (!_open.Remove(id)) return;
            Write(new Line { Accepted = id }, flush: false);
            if (_file.Length <= CompactAt) return;
            _file.Dispose();
            _file = Rewrite();
        }
    }

    public void Dispose()
    {
        lock (_gate) _file.Dispose();
    }

    private void Append(string id, Line line)
    {
        lock (_gate)
        {
            Write(line, flush: true);
            _open[id] = line;
        }
    }

    private void Write(Line line, bool flush)
    {
        // Der Umbruch davor trennt von einer Zeile, die ein früherer Schreibfehler halb hinterlassen hat.
        _file.Write(Encoding.UTF8.GetBytes("\n" + SetzereiJson.Write(line) + "\n"));
        _file.Flush(flushToDisk: flush);
    }

    private FileStream Rewrite()
    {
        var text = new StringBuilder(SetzereiJson.Write(new Line { Epoch = Epoch, Boots = Boots })).Append('\n');
        foreach (var line in _open.Values) text.Append(SetzereiJson.Write(line)).Append('\n');
        DataFolder.WritePrivateFile(_path, Encoding.UTF8.GetBytes(text.ToString()));
        return new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
    }

    private sealed record Line
    {
        public long Epoch { get; init; }
        public IReadOnlyList<string>? Boots { get; init; }
        public string? Sending { get; init; }
        public DateTimeOffset? At { get; init; }
        public AgentResult? Result { get; init; }
        public string? Accepted { get; init; }
    }
}
