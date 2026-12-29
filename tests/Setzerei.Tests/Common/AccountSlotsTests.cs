// SPDX-License-Identifier: MIT
using Setzerei.Core;
using Setzerei.Core.Security;

namespace Setzerei.Tests.Common;

/// <summary>Ein Konto belegt nie alle Plätze.</summary>
public sealed class AccountSlotsTests
{
    private static readonly TimeSpan Now = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task One_account_leaves_room_for_others()
    {
        var slots = new AccountSlots(8);
        var greedy = Actor("a");
        var held = new List<IDisposable>();
        while (await slots.EnterAsync(greedy, Now, default) is { } slot) held.Add(slot);
        Assert.Equal((6, 6), (held.Count, slots.PerAccount));
        using (var other = await slots.EnterAsync(Actor("b"), Now, default)) Assert.NotNull(other);
        // Ein freier Platz geht wieder an das erste Konto; doppeltes Freigeben zählt nicht doppelt.
        held[0].Dispose();
        held[0].Dispose();
        held[0] = (await slots.EnterAsync(greedy, Now, default))!;
        Assert.NotNull(held[0]);
        Assert.Null(await slots.EnterAsync(greedy, Now, default));
        held.ForEach(h => h.Dispose());
        Assert.Equal(8, slots.Free);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(24, 18)]
    public void The_share_is_always_less_than_all(int total, int share) => Assert.Equal(share, new AccountSlots(total).PerAccount);

    [Fact]
    public async Task Waiting_can_be_cancelled_without_losing_a_slot()
    {
        var slots = new AccountSlots(2);
        using var first = await slots.EnterAsync(Actor("a"), Now, default);
        using var cancel = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slots.EnterAsync(Actor("a"), Timeout.InfiniteTimeSpan, cancel.Token));
        first!.Dispose();
        using var again = await slots.EnterAsync(Actor("a"), Now, default);
        Assert.NotNull(again);
    }

    private static Actor Actor(string id) => new(id, id, ActorKind.User, null, null);
}
