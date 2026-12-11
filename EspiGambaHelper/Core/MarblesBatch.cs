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

/// <summary>
/// One press of "Add current party members to marbles": everybody who was in the party or alliance at that moment,
/// sent to SimpleMarbles one at a time. A refusal means no game is open or entries are closed, which holds for the
/// rest of the party too, so it ends the batch instead of being tried again.
/// </summary>
public sealed class MarblesBatch
{
    /// <summary>SimpleMarbles gives a player one to four marbles and clamps anything else.</summary>
    public const int MinMarbles = 1;
    public const int MaxMarbles = 4;

    private readonly Queue<MarblesEntry> waiting = new();

    /// <summary>Somebody is still waiting to be sent.</summary>
    public bool Active => waiting.Count > 0;
    public int SentCount { get; private set; }
    public int WaitingCount => waiting.Count;
    public string? LastStatus { get; private set; }

    public static int Clamp(int marbles) => Math.Clamp(marbles, MinMarbles, MaxMarbles);

    /// <summary>
    /// Queues every member of <paramref name="roster"/> once. False while an earlier press is still being sent, which
    /// that press then finishes untouched, and when there is nobody to add.
    /// </summary>
    public bool Start(MarblesSettings settings, IEnumerable<PlayerIdentity> roster, Func<PlayerIdentity, bool> isVip)
    {
        if (Active) return false;
        if (settings.PlayerMarbles is < MinMarbles or > MaxMarbles || settings.VipMarbles is < MinMarbles or > MaxMarbles)
            throw new ArgumentException($"Marbles per player and per VIP must be from {MinMarbles} to {MaxMarbles}.");
        SentCount = 0;
        foreach (var player in roster.DistinctBy(player => player.Key))
            waiting.Enqueue(new MarblesEntry(player, isVip(player) ? settings.VipMarbles : settings.PlayerMarbles));
        LastStatus = Active ? null : "Nobody in your party or alliance to add.";
        return Active;
    }

    /// <summary>Who to send next, null when nobody is waiting. They stay first in line until <see cref="Complete"/> says how it went.</summary>
    public MarblesEntry? Next() => waiting.TryPeek(out var entry) ? entry : null;

    /// <param name="wasSent">What AddPlayerIPC answered: true when the add went to the server, which can still refuse it.</param>
    public void Complete(MarblesEntry entry, bool wasSent)
    {
        if (!waiting.TryPeek(out var first) || !ReferenceEquals(first, entry)) return;
        if (!wasSent)
        {
            Stop(SentCount == 0
                ? "SimpleMarbles did not take anybody. It needs an open race that still takes entries."
                : $"SimpleMarbles stopped taking entries at {entry.Player.Name}, {Players(waiting.Count)} not added.");
            return;
        }
        waiting.Dequeue();
        SentCount++;
        LastStatus = Active
            ? $"Sent {entry.Player.Name} with {(entry.Marbles == 1 ? "1 marble" : $"{entry.Marbles} marbles")}, {waiting.Count} to go."
            : $"Sent {Players(SentCount)} to SimpleMarbles.";
    }

    /// <summary>Drops whoever has not been sent yet.</summary>
    public void Stop(string? status = null)
    {
        waiting.Clear();
        if (status != null) LastStatus = status;
    }

    private static string Players(int count) => count == 1 ? "1 player" : $"{count} players";
}
