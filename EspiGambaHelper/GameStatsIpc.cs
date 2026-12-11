using ECommons.EzIpcManager;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EspiGambaHelper;

/// <summary>
/// SimpleBlackjack IPC. The round payloads are subscribed as <see cref="object"/> so Dalamud hands over SimpleBlackjack's
/// own objects; they are re-serialized to JSON here because their JsonProperty names are the only stable member names.
/// </summary>
internal sealed class BlackjackIpc
{
    [EzIPC("GetStats")] private Func<string, object?> GetStatsIPC = null!;
    [EzIPC("GetArchives")] private Func<Dictionary<string, string>?> GetArchivesIPC = null!;

    public event Action<string>? RoundFinished;

    public BlackjackIpc() => EzIPC.Init(this, "SimpleBlackjack", SafeWrapper.None);

    [EzIPCEvent("OnGameFinishedEx")]
    private void OnGameFinishedEx(object? payload) => RoundFinished?.Invoke(ToJson(payload));

    /// <summary>One JSON array of rounds per archive. Must run on the game thread: SimpleBlackjack reads its own state.</summary>
    public List<string> GetArchivedRoundsJson()
    {
        var archives = GetArchivesIPC() ?? [];
        return archives.Keys.Select(archiveId => ToJson(GetStatsIPC(archiveId))).ToList();
    }

    private static string ToJson(object? payload) => payload switch
    {
        null => "",
        string text => text,
        JToken token => token.ToString(Formatting.None),
        _ => JsonConvert.SerializeObject(payload),
    };
}

/// <summary>SimpleWheel IPC: GameEndedIPC fires once per game after its last spin; the archive is newest first, capped at 20000.</summary>
internal sealed class WheelIpc
{
    public const int MaxArchiveLimit = 20000;

    [EzIPC] private Func<Task<string>> GetArchiveIPC = null!;
    [EzIPC] private Func<int, Task<string>> GetArchiveLimitIPC = null!;

    public event Action<string>? GameEnded;

    public WheelIpc() => EzIPC.Init(this, "SimpleWheel", SafeWrapper.None);

    [EzIPCEvent("GameEndedIPC")]
    private void OnGameEnded(string json) => GameEnded?.Invoke(json);

    public Task<string> GetArchiveAsync()
    {
        try { return GetArchiveLimitIPC(MaxArchiveLimit); }
        catch (Dalamud.Plugin.Ipc.Exceptions.IpcNotReadyError) { return GetArchiveIPC(); }
    }
}

/// <summary>
/// SimpleMarbles IPC. RaceEnded (no IPC suffix, unlike its siblings) fires after every race, in a tournament only after
/// the last one, and carries no gil: the archive list and the per-game detail do. SimpleMarbles keeps one pending detail
/// request, so two GetGameArchiveIPC calls at once make the first come back as "{}".
/// </summary>
internal sealed class MarblesIpc
{
    [EzIPC] private Func<Task<string>> GetArchiveIPC = null!;
    [EzIPC] private Func<string, Task<string>> GetGameArchiveIPC = null!;
    [EzIPC] private Func<string, int, bool> AddPlayerIPC = null!;

    public event Action<string>? RaceEnded;

    public MarblesIpc() => EzIPC.Init(this, "SimpleMarbles", SafeWrapper.None);

    [EzIPCEvent("RaceEnded")]
    private void OnRaceEnded(string json) => RaceEnded?.Invoke(json);

    /// <summary>One summary per game the account can see, as a JSON array; "[]" when SimpleMarbles has none loaded.</summary>
    public Task<string> GetArchiveAsync() => GetArchiveIPC();

    /// <summary>Players, races and totals of one game; "{}" when the server does not answer within five seconds.</summary>
    public Task<string> GetGameAsync(string gameId) => GetGameArchiveIPC(gameId);

    /// <summary>
    /// Adds a player to the open race, as SimpleMarbles' own Add Player button does. <paramref name="name"/> is "Name" or
    /// "Name@World", <paramref name="marbles"/> 1 to 4 (a started tournament always adds 1). True when the add went to the
    /// server, which can still refuse it. False when no game is open or entries cannot change right now, with the reason
    /// in SimpleMarbles' log. Game thread only: it reads SimpleMarbles' state.
    /// </summary>
    public bool AddPlayer(string name, int marbles) => AddPlayerIPC(name, marbles);
}
