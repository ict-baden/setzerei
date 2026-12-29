// SPDX-License-Identifier: MIT
using System.Security.Cryptography;

namespace Setzerei.Agent;

/// <summary>Holt Druckdaten eines Auftrags vom Server und hängt sie an, was schon da ist. Wirft <see cref="LinkException"/>, wenn die Leitung abreißt.</summary>
internal delegate Task DataSource(string order, PrintData data, CancellationToken ct);

/// <summary>Druckdaten auf dem Weg vom Server, nur im Speicher. Reißt die Leitung ab, bleibt der Anfang stehen, und der nächste Versuch holt den Rest.</summary>
internal sealed class PrintData
{
    private readonly MemoryStream _bytes = new();

    /// <summary>So viele Bytes sind da.</summary>
    public long Length => _bytes.Length;

    /// <summary>Größe laut Server, sobald er sie genannt hat.</summary>
    public long? Total { get; private set; }

    public bool IsComplete => Total is { } total && Length >= total;

    /// <summary>Wird nach jedem Stück aufgerufen.</summary>
    public Action Grown { get; set; } = () => { };

    public ReadOnlyMemory<byte> Bytes => _bytes.GetBuffer().AsMemory(0, (int)_bytes.Length);

    /// <summary>Der Server nennt die Größe; das Holen beginnt oder geht weiter.</summary>
    public void Expect(long? total)
    {
        Total = total;
        if (total > _bytes.Capacity) _bytes.Capacity = (int)total;
    }

    public void Append(ReadOnlySpan<byte> part)
    {
        _bytes.Write(part);
        Grown();
    }

    /// <summary>Alles ist übertragen, auch wenn der Server vorher keine Größe nennen konnte.</summary>
    public void Complete() => Total ??= Length;

    /// <summary>Von vorn: Der Anfang passt nicht zum Rest.</summary>
    public void Clear()
    {
        _bytes.SetLength(0);
        Total = null;
    }

    public bool Matches(string sha256) => string.Equals(Convert.ToHexString(SHA256.HashData(Bytes.Span)), sha256, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Druckdaten, die schon hier sind, aber noch nicht gesendet: Bietet der Server denselben Auftrag noch einmal an, müssen sie nicht ein
/// zweites Mal über eine langsame Leitung. Begrenzt nach Zahl, Größe und Zeit.
/// </summary>
internal sealed class PrintDataCache(TimeProvider time)
{
    private const int MaxCount = 4;
    private const long MaxBytes = 256L * 1024 * 1024;
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (PrintData Data, DateTimeOffset At)> _kept = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Nimmt heraus, was zu dieser Prüfsumme da ist; ein zweiter Auftrag mit denselben Daten holt sie währenddessen selbst.</summary>
    public PrintData Take(string sha256)
    {
        lock (_gate) return _kept.Remove(sha256, out var known) ? known.Data : new PrintData();
    }

    public void Keep(string sha256, PrintData data)
    {
        data.Grown = () => { };
        lock (_gate)
        {
            if (data.Length == 0 || (_kept.TryGetValue(sha256, out var other) && other.Data.Length >= data.Length)) return;
            _kept[sha256] = (data, time.GetUtcNow());
            while (_kept.Count > MaxCount || (_kept.Count > 1 && _kept.Values.Sum(k => k.Data.Length) > MaxBytes)) _kept.Remove(_kept.MinBy(k => k.Value.At).Key);
        }
    }

    public void Forget(string sha256)
    {
        lock (_gate) _kept.Remove(sha256);
    }

    /// <summary>Wirft weg, was niemand mehr haben wollte.</summary>
    public void Trim()
    {
        var before = time.GetUtcNow() - MaxAge;
        lock (_gate)
        {
            foreach (var old in _kept.Where(k => k.Value.At < before).Select(k => k.Key).ToList()) _kept.Remove(old);
        }
    }
}
