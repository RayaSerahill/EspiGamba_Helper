using EspiGambaHelper.Core;
using Xunit;

namespace EspiGambaHelper.Tests;

public sealed class MarblesRoundTests
{
    private static readonly PlayerIdentity Alice = new("Alice Example", 21, "Ravana");
    private static readonly PlayerIdentity Bob = new("Bob Example", 33, "Odin");
    private static readonly PlayerIdentity Carol = new("Carol Example", 21, "Ravana");
    private static readonly MarblesSettings Settings = new(1, 3);

    private static bool Nobody(PlayerIdentity player) => false;

    /// <summary>Sends everybody the round still wants, the way the plugin does one step at a time.</summary>
    private static List<MarblesEntry> SendAll(MarblesRound round, IReadOnlyList<PlayerIdentity> roster, Func<PlayerIdentity, bool> isVip)
    {
        var entries = new List<MarblesEntry>();
        while (round.Next(roster, isVip) is { } entry)
        {
            round.Complete(entry, true);
            entries.Add(entry);
        }
        return entries;
    }

    [Fact]
    public void EveryMemberIsSentOnceWithPlayerOrVipMarbles()
    {
        var round = new MarblesRound();
        round.Enable(Settings);
        var entries = SendAll(round, [Alice, Bob, Carol], player => player == Bob);
        Assert.Equal([Alice, Bob, Carol], entries.Select(e => e.Player));
        Assert.Equal([1, 3, 1], entries.Select(e => e.Marbles));
        Assert.Equal(["Alice Example@Ravana", "Bob Example@Odin", "Carol Example@Ravana"], entries.Select(e => e.Target));
        Assert.Equal(3, round.SentCount);
        Assert.Equal(0, round.WaitingCount);
        Assert.Equal("Sent Carol Example to SimpleMarbles with 1 marble.", round.LastStatus);
        Assert.Null(round.Next([Alice, Bob, Carol], Nobody));
    }

    [Fact]
    public void RefusedMemberStaysWaitingAndIsOfferedAgain()
    {
        var round = new MarblesRound();
        round.Enable(Settings);
        var first = round.Next([Alice, Bob], player => player == Alice)!;
        Assert.Equal(2, round.WaitingCount);
        round.Complete(first, false);
        Assert.Equal(0, round.SentCount);
        Assert.Equal(2, round.WaitingCount);
        Assert.Contains("did not take Alice Example", round.LastStatus);
        var again = round.Next([Alice, Bob], player => player == Alice)!;
        Assert.Equal(Alice, again.Player);
        round.Complete(again, true);
        Assert.Equal(1, round.SentCount);
        Assert.Equal(1, round.WaitingCount);
        Assert.Equal("Sent Alice Example to SimpleMarbles with 3 marbles.", round.LastStatus);
        Assert.Equal(Bob, round.Next([Alice, Bob], Nobody)!.Player);
    }

    [Fact]
    public void LateJoinersAreSentAndLeaversAreForgottenInTheCount()
    {
        var round = new MarblesRound();
        round.Enable(Settings);
        SendAll(round, [Alice], Nobody);
        Assert.Null(round.Next([Alice], Nobody));
        var late = round.Next([Alice, Bob, Bob], Nobody)!;
        Assert.Equal(Bob, late.Player);
        Assert.Equal(1, round.WaitingCount);
        // Bob left before he was sent: nobody is waiting any more, and he was never counted as sent.
        Assert.Null(round.Next([Alice], Nobody));
        Assert.Equal(0, round.WaitingCount);
        Assert.Equal(1, round.SentCount);
    }

    [Fact]
    public void SameNameOnAnotherWorldIsADifferentPlayer()
    {
        var round = new MarblesRound();
        round.Enable(Settings);
        var twin = new PlayerIdentity("Alice Example", 33, "Odin");
        Assert.Equal(["Alice Example@Ravana", "Alice Example@Odin"], SendAll(round, [Alice, twin], Nobody).Select(e => e.Target));
    }

    [Fact]
    public void DisablingStopsTheRoundAndEnablingStartsOver()
    {
        var round = new MarblesRound();
        Assert.False(round.Enabled);
        Assert.Null(round.Next([Alice], Nobody));
        round.Enable(Settings);
        var pending = round.Next([Alice, Bob], Nobody)!;
        round.Complete(pending, true);
        round.Disable();
        Assert.False(round.Enabled);
        Assert.Null(round.Next([Alice, Bob], Nobody));
        // An answer that arrives after the round was switched off changes nothing.
        round.Complete(new MarblesEntry(Bob, 1), true);
        Assert.Equal(1, round.SentCount);
        round.Enable(new MarblesSettings(4, 2));
        Assert.Equal(0, round.SentCount);
        Assert.Null(round.LastStatus);
        var entries = SendAll(round, [Alice, Bob], player => player == Bob);
        Assert.Equal([4, 2], entries.Select(e => e.Marbles));
    }

    [Fact]
    public void EnablingTwiceKeepsTheRunningRound()
    {
        var round = new MarblesRound();
        round.Enable(Settings);
        SendAll(round, [Alice], Nobody);
        round.Enable(new MarblesSettings(4, 4));
        Assert.Equal(1, round.SentCount);
        Assert.Equal(1, round.Next([Alice, Bob], Nobody)!.Marbles);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(5, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 5)]
    [InlineData(-3, 2)]
    public void MarbleCountsOutsideOneToFourAreRejected(int player, int vip)
    {
        var round = new MarblesRound();
        Assert.Throws<ArgumentException>(() => round.Enable(new MarblesSettings(player, vip)));
        Assert.False(round.Enabled);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(4, 4)]
    [InlineData(5, 4)]
    [InlineData(int.MaxValue, 4)]
    public void ClampKeepsCountsWithinWhatSimpleMarblesTakes(int value, int expected) => Assert.Equal(expected, MarblesRound.Clamp(value));
}
