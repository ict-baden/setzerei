// SPDX-License-Identifier: MIT
using Setzerei.Core.Security;

namespace Setzerei.Core;

/// <summary>
/// Begrenzt Rechenarbeit in der Zahl, insgesamt und je Konto: Ein Konto mit vielen teuren Vorlagen belegt nie alle Plätze, die anderen kommen
/// weiter an die Reihe. Wer über seinem Anteil liegt, wartet vor den gemeinsamen Plätzen und hält dort nichts besetzt.
/// </summary>
/// <param name="total">Plätze insgesamt, mindestens zwei.</param>
internal sealed class AccountSlots(int total)
{
    private readonly SemaphoreSlim _all = new(total, total);
    private readonly Dictionary<string, Share> _shares = new(StringComparer.Ordinal);

    /// <summary>Plätze, die ein Konto höchstens gleichzeitig belegt: drei Viertel, aber immer einer weniger als alle.</summary>
    public int PerAccount { get; } = Math.Clamp(total * 3 / 4, 1, Math.Max(1, total - 1));

    /// <summary>Freie Plätze.</summary>
    public int Free => _all.CurrentCount;

    /// <summary>Wartet auf einen Platz; <c>null</c>, wenn in <paramref name="wait"/> keiner frei wurde. Der Platz wird mit <see cref="IDisposable.Dispose"/> frei.</summary>
    public async Task<IDisposable?> EnterAsync(Actor actor, TimeSpan wait, CancellationToken ct)
    {
        var key = $"{actor.Kind}:{actor.Id}";
        Share share;
        lock (_shares)
        {
            if (!_shares.TryGetValue(key, out share!)) _shares[key] = share = new Share(new SemaphoreSlim(PerAccount, PerAccount));
            share.Users++;
        }
        var started = Environment.TickCount64;
        var own = false;
        try
        {
            own = await share.Slots.WaitAsync(wait, ct);
            if (own)
            {
                var rest = wait == Timeout.InfiniteTimeSpan ? wait : TimeSpan.FromMilliseconds(Math.Max(0, wait.TotalMilliseconds - (Environment.TickCount64 - started)));
                if (await _all.WaitAsync(rest, ct)) return new Slot(this, key, share);
            }
        }
        catch
        {
            Leave(key, share, own);
            throw;
        }
        Leave(key, share, own);
        return null;
    }

    private void Leave(string key, Share share, bool own)
    {
        if (own) share.Slots.Release();
        lock (_shares)
        {
            if (--share.Users == 0) _shares.Remove(key);
        }
    }

    private sealed class Share(SemaphoreSlim slots)
    {
        public SemaphoreSlim Slots => slots;
        public int Users { get; set; }
    }

    private sealed class Slot(AccountSlots owner, string key, Share share) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            owner._all.Release();
            owner.Leave(key, share, own: true);
        }
    }
}
