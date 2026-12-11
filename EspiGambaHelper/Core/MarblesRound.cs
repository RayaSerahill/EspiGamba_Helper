namespace EspiGambaHelper.Core;

public sealed record MarblesSettings(int PlayerMarbles, int VipMarbles);

public sealed record MarblesEntry(PlayerIdentity Player, int Marbles)
{
    /// <summary>"Name@World", the form SimpleMarbles.AddPlayerIPC takes.</summary>
    public string Target => $"{Player.Name}@{Player.WorldName}";
}

/// <summary>
/// One round of putting the party into the race that is open in SimpleMarbles. Every member is sent once. A member
/// SimpleMarbles would not take (no game open, or entries closed) stays waiting and is tried again, and so does anybody
/// who joins the party while the round is on. Disabling and enabling starts over for the next race.
/// </summary>
public sealed class MarblesRound
{
    /// <summary>SimpleMarbles gives a player one to four marbles and clamps anything else.</summary>
    public const int MinMarbles = 1;
    public const int MaxMarbles = 4;

    private readonly HashSet<string> sent = [];
    private MarblesSettings? settings;

    public bool Enabled => settings != null;
    public int SentCount => sent.Count;
    /// <summary>Members of the last roster seen who are not in yet.</summary>
    public int WaitingCount { get; private set; }
    public string? LastStatus { get; private set; }

    public static int Clamp(int marbles) => Math.Clamp(marbles, MinMarbles, MaxMarbles);

    public void Enable(MarblesSettings newSettings)
    {
        if (Enabled) return;
        if (newSettings.PlayerMarbles is < MinMarbles or > MaxMarbles || newSettings.VipMarbles is < MinMarbles or > MaxMarbles)
            throw new ArgumentException($"Marbles per player and per VIP must be from {MinMarbles} to {MaxMarbles}.");
        settings = newSettings;
        sent.Clear();
        WaitingCount = 0;
        LastStatus = null;
    }

    public void Disable() => settings = null;

    /// <summary>The first member of <paramref name="roster"/> who has not been sent this round, null when everybody is in.</summary>
    public MarblesEntry? Next(IEnumerable<PlayerIdentity> roster, Func<PlayerIdentity, bool> isVip)
    {
        if (settings == null) return null;
        var waiting = roster.Where(player => !sent.Contains(player.Key)).DistinctBy(player => player.Key).ToList();
        WaitingCount = waiting.Count;
        if (waiting.Count == 0) return null;
        return new MarblesEntry(waiting[0], isVip(waiting[0]) ? settings.VipMarbles : settings.PlayerMarbles);
    }

    /// <param name="wasSent">What AddPlayerIPC answered: true when the add went to the server, which can still refuse it.</param>
    public void Complete(MarblesEntry entry, bool wasSent)
    {
        if (settings == null) return;
        if (!wasSent)
        {
            LastStatus = $"SimpleMarbles did not take {entry.Player.Name}. It needs an open race that still takes entries, trying again shortly.";
            return;
        }
        if (sent.Add(entry.Player.Key) && WaitingCount > 0) WaitingCount--;
        LastStatus = $"Sent {entry.Player.Name} to SimpleMarbles with {entry.Marbles} {(entry.Marbles == 1 ? "marble" : "marbles")}.";
    }
}
