using EspiGambaHelper.Core;
using Xunit;

namespace EspiGambaHelper.Tests;

public sealed class MarblesBatchTests
{
    private static readonly PlayerIdentity Alice = new("Alice Example", 21, "Ravana");
    private static readonly PlayerIdentity Bob = new("Bob Example", 33, "Odin");
    private static readonly PlayerIdentity Carol = new("Carol Example", 21, "Ravana");
    private static readonly MarblesSettings Settings = new(1, 3);

    private static bool Nobody(PlayerIdentity player) => false;

    /// <summary>Sends everybody who is waiting, the way the plugin does one step at a time.</summary>
    private static List<MarblesEntry> SendAll(MarblesBatch batch)
    {
        var entries = new List<MarblesEntry>();
        while (batch.Next() is { } entry)
        {
            batch.Complete(entry, true);
            entries.Add(entry);
        }
        return entries;
    }

    [Fact]
    public void OnePressSendsEveryMemberOnceWithPlayerOrVipMarbles()
    {
        var batch = new MarblesBatch();
        Assert.False(batch.Active);
        Assert.Null(batch.Next());
        Assert.True(batch.Start(Settings, [Alice, Bob, Carol, Bob], player => player == Bob));
        Assert.True(batch.Active);
        Assert.Equal(3, batch.WaitingCount);
        Assert.Null(batch.LastStatus);
        var first = batch.Next()!;
        Assert.Same(first, batch.Next());
        batch.Complete(first, true);
        Assert.Equal("Sent Alice Example with 1 marble, 2 to go.", batch.LastStatus);
        batch.Complete(batch.Next()!, true);
        Assert.Equal("Sent Bob Example with 3 marbles, 1 to go.", batch.LastStatus);
        var last = Assert.Single(SendAll(batch));
        Assert.Equal(("Carol Example@Ravana", 1), (last.Target, last.Marbles));
        Assert.False(batch.Active);
        Assert.Equal(3, batch.SentCount);
        Assert.Equal(0, batch.WaitingCount);
        Assert.Equal("Sent 3 players to SimpleMarbles.", batch.LastStatus);
        Assert.Null(batch.Next());
    }

    [Fact]
    public void RefusalEndsTheBatchBecauseNoRaceTakesEntries()
    {
        var batch = new MarblesBatch();
        batch.Start(Settings, [Alice, Bob, Carol], Nobody);
        batch.Complete(batch.Next()!, false);
        Assert.False(batch.Active);
        Assert.Equal(0, batch.SentCount);
        Assert.Equal("SimpleMarbles did not take anybody. It needs an open race that still takes entries.", batch.LastStatus);
        // Entries closed after the first player went in: the two who are left are named as not added.
        batch.Start(Settings, [Alice, Bob, Carol], Nobody);
        batch.Complete(batch.Next()!, true);
        batch.Complete(batch.Next()!, false);
        Assert.False(batch.Active);
        Assert.Equal(1, batch.SentCount);
        Assert.Equal("SimpleMarbles stopped taking entries at Bob Example, 2 players not added.", batch.LastStatus);
    }

    [Fact]
    public void PressingAgainAddsWhoeverIsInThePartyThen()
    {
        var batch = new MarblesBatch();
        batch.Start(Settings, [Alice], Nobody);
        SendAll(batch);
        Assert.Equal("Sent 1 player to SimpleMarbles.", batch.LastStatus);
        Assert.True(batch.Start(new MarblesSettings(4, 2), [Alice, Bob], player => player == Bob));
        Assert.Equal(0, batch.SentCount);
        Assert.Equal([4, 2], SendAll(batch).Select(e => e.Marbles));
        Assert.Equal(2, batch.SentCount);
    }

    [Fact]
    public void PressWhileSendingChangesNothing()
    {
        var batch = new MarblesBatch();
        batch.Start(Settings, [Alice, Bob], Nobody);
        batch.Complete(batch.Next()!, true);
        Assert.False(batch.Start(new MarblesSettings(4, 4), [Carol], Nobody));
        Assert.Equal(1, batch.SentCount);
        var rest = Assert.Single(SendAll(batch));
        Assert.Equal((Bob, 1), (rest.Player, rest.Marbles));
    }

    [Fact]
    public void EmptyPartySaysSoAndStaysIdle()
    {
        var batch = new MarblesBatch();
        Assert.False(batch.Start(Settings, [], Nobody));
        Assert.False(batch.Active);
        Assert.Equal("Nobody in your party or alliance to add.", batch.LastStatus);
    }

    [Fact]
    public void SameNameOnAnotherWorldIsADifferentPlayer()
    {
        var batch = new MarblesBatch();
        var twin = new PlayerIdentity("Alice Example", 33, "Odin");
        batch.Start(Settings, [Alice, twin], Nobody);
        Assert.Equal(["Alice Example@Ravana", "Alice Example@Odin"], SendAll(batch).Select(e => e.Target));
    }

    [Fact]
    public void StopDropsTheUnsentAndIgnoresLateAnswers()
    {
        var batch = new MarblesBatch();
        batch.Start(Settings, [Alice, Bob], Nobody);
        var pending = batch.Next()!;
        batch.Stop();
        Assert.False(batch.Active);
        Assert.Null(batch.LastStatus);
        batch.Complete(pending, true);
        Assert.Equal(0, batch.SentCount);
        // An entry from before the stop is not mistaken for its namesake in the next press.
        batch.Start(Settings, [Alice, Bob], Nobody);
        batch.Complete(pending, true);
        Assert.Equal(0, batch.SentCount);
        Assert.Equal(2, batch.WaitingCount);
        batch.Stop("Stopped.");
        Assert.Equal("Stopped.", batch.LastStatus);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(5, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 5)]
    [InlineData(-3, 2)]
    public void MarbleCountsOutsideOneToFourAreRejected(int player, int vip)
    {
        var batch = new MarblesBatch();
        Assert.Throws<ArgumentException>(() => batch.Start(new MarblesSettings(player, vip), [Alice], Nobody));
        Assert.False(batch.Active);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(4, 4)]
    [InlineData(5, 4)]
    [InlineData(int.MaxValue, 4)]
    public void ClampKeepsCountsWithinWhatSimpleMarblesTakes(int value, int expected) => Assert.Equal(expected, MarblesBatch.Clamp(value));
}
