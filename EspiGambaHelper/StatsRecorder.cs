using Dalamud.Plugin.Ipc.Exceptions;
using EspiGambaHelper.Core;

namespace EspiGambaHelper;

/// <summary>
/// Owns the local stats database, records games as SimpleBlackjack, SimpleScratch, SimpleWheel and SimpleMarbles
/// announce them, and imports whatever those plugins have archived. Live events arrive on the sending plugin's thread.
/// </summary>
internal sealed class StatsRecorder : IDisposable
{
    private const int RecentLimit = 200;
    /// <summary>How far a server-side archived_at may sit from the moment a live scratch event arrived and still be that game.</summary>
    private static readonly TimeSpan ScratchArchiveWindow = TimeSpan.FromMinutes(10);
    /// <summary>SimpleMarbles waits five seconds on a detail the server does not send, so this many in a row end an import's asking.</summary>
    private const int MaxMarblesMisses = 3;

    private readonly StatsStore store;
    private readonly ScratchIpc scratch;
    private readonly BlackjackIpc? blackjack;
    private readonly WheelIpc? wheel;
    private readonly MarblesIpc? marbles;
    /// <summary>One marbles conversation at a time: SimpleMarbles answers a single detail request and drops the one before it.</summary>
    private readonly SemaphoreSlim marblesGate = new(1, 1);
    private long version;
    private int importing;
    private volatile bool disposed;

    internal string DatabasePath { get; }
    /// <summary>The logged-in character, kept current by the plugin on the game thread; null while logged out.</summary>
    internal string? Character { get; private set; }
    internal bool LiveEnabled { get; private set; }
    /// <summary>Only set when a live game could not be recorded; the next good one clears it.</summary>
    internal string? LastLiveStatus { get; private set; }
    /// <summary>Only set when an import failed outright; a finished import clears it.</summary>
    internal string? LastImportStatus { get; private set; }
    internal string? LastDeleteStatus { get; private set; }
    internal bool Importing => Volatile.Read(ref importing) == 1;
    /// <summary>Changes whenever rows were added, so the UI knows to re-query.</summary>
    internal long Version => Interlocked.Read(ref version);

    /// <param name="marbles">The plugin's SimpleMarbles IPC, shared with the Marbles tab; null when it could not be set up.</param>
    public StatsRecorder(string databasePath, ScratchIpc scratch, bool liveEnabled, MarblesIpc? marbles = null)
    {
        DatabasePath = databasePath;
        store = StatsStore.Open(databasePath);
        this.scratch = scratch;
        LiveEnabled = liveEnabled;
        blackjack = TryInit(() => new BlackjackIpc(), "SimpleBlackjack");
        wheel = TryInit(() => new WheelIpc(), "SimpleWheel");
        this.marbles = marbles;
        if (blackjack != null) blackjack.RoundFinished += OnBlackjackRound;
        scratch.GameEnded += OnScratchGame;
        if (wheel != null) wheel.GameEnded += OnWheelGame;
        if (marbles != null) marbles.RaceEnded += OnMarblesRace;
        Plugin.Log.Information($"Stats database opened at {databasePath} ({store.Count()} games recorded).");
    }

    private static T? TryInit<T>(Func<T> create, string plugin) where T : class
    {
        try { return create(); }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"Could not set up {plugin} IPC; its games will not be recorded.");
            return null;
        }
    }

    internal void SetCharacter(string? character) =>
        Character = string.IsNullOrWhiteSpace(character) ? null : character;

    internal void SetLiveEnabled(bool enabled) => LiveEnabled = enabled;

    private void OnBlackjackRound(string json) =>
        Record("blackjack round", json, () => BlackjackRounds.Parse(json, live: true, Character ?? ""));

    // Themes are shared between dealers, so a live wheel or scratch game is not necessarily this character's.
    // Wheel events name their host; scratch events do not, so SimpleScratch is asked who the player belongs to.
    private void OnScratchGame(string json)
    {
        if (!Accepting("scratch game")) return;
        var receivedAt = DateTimeOffset.UtcNow;
        _ = Task.Run(() => RecordScratchGameAsync(json, receivedAt));
    }

    private async Task RecordScratchGameAsync(string json, DateTimeOffset receivedAt)
    {
        GameRecord? game;
        try
        {
            game = ScratchGames.ParseLive(json, receivedAt);
            if (game != null) game = await ResolveScratchHostAsync(game, ScratchGames.PlayerId(json), receivedAt).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LastLiveStatus = "Could not record a scratch game. See /xllog.";
            Plugin.Log.Error(ex, $"Could not record a scratch game: {json}");
            return;
        }
        Record("scratch game", json, () => game == null ? [] : [game]);
    }

    /// <summary>
    /// The player list says whose player it is. A game the server has already ended is only in the archive, which
    /// also knows the card prices, so that row replaces the live one. Otherwise the game is kept without a host and
    /// stays hidden until an import links it to its archive row.
    /// </summary>
    private async Task<GameRecord> ResolveScratchHostAsync(GameRecord game, string playerId, DateTimeOffset receivedAt)
    {
        var self = Character;
        try
        {
            var players = await InvokeAsync(scratch.GetPlayersAsync).ConfigureAwait(false);
            if (ScratchGames.HostOfPlayer(players, playerId, self) is { } host) return game with { Host = host };
            var archive = await InvokeAsync(scratch.GetArchiveAsync).ConfigureAwait(false);
            if (ScratchGames.FindArchived(archive, game, receivedAt, ScratchArchiveWindow, self) is { } archived) return archived;
            Plugin.Log.Warning($"Scratch player {playerId} is in neither SimpleScratch's player list nor its archive; recording the game without a host.");
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Could not look up who hosted a scratch game; recording it without a host.");
        }
        return game;
    }

    private void OnWheelGame(string json) =>
        Record("wheel game", json, () => WheelGames.ParseLive(json, DateTimeOffset.UtcNow) is { } game ? [game] : []);

    // A race only says who won. SimpleMarbles is asked what the whole game stands at now, and that replaces the game's row.
    private void OnMarblesRace(string json)
    {
        if (!Accepting("marbles race")) return;
        _ = Task.Run(() => RecordMarblesRaceAsync(json));
    }

    private async Task RecordMarblesRaceAsync(string json)
    {
        GameRecord? game = null;
        try
        {
            var id = MarblesGames.RaceGameId(json);
            if (id.Length > 0) game = await FetchMarblesGameAsync(id).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LastLiveStatus = "Could not record a marbles race. See /xllog.";
            Plugin.Log.Error(ex, $"Could not record a marbles race: {json}");
            return;
        }
        Record("marbles race", json, () => game == null ? [] : [game]);
    }

    /// <summary>
    /// The game's detail, which knows what the players are owed. Without one the archive summary stands in: it only
    /// counts gil already handed over, so its row stays live until an import finds the detail.
    /// </summary>
    private async Task<GameRecord?> FetchMarblesGameAsync(string id)
    {
        await marblesGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var self = Character;
            if (MarblesGames.ParseGame(await InvokeAsync(() => marbles!.GetGameAsync(id)).ConfigureAwait(false)) is { } game) return game;
            Plugin.Log.Warning($"SimpleMarbles has no detail for game {id}; recording its archive summary instead.");
            var archive = await InvokeAsync(marbles!.GetArchiveAsync).ConfigureAwait(false);
            return MarblesGames.ParseArchive(archive, self).FirstOrDefault(entry => entry.Key == MarblesGames.Key(id));
        }
        finally
        {
            marblesGate.Release();
        }
    }

    private bool Accepting(string what) => !disposed && LiveEnabled;

    private void Record(string what, string json, Func<List<GameRecord>> parse)
    {
        if (!Accepting(what)) return;
        try
        {
            var records = parse();
            if (records.Count == 0)
            {
                LastLiveStatus = $"Ignored a {what} with no usable data. See /xllog.";
                Plugin.Log.Warning($"Unusable {what} payload: {json}");
                return;
            }
            foreach (var record in records) store.Add(record);
            LastLiveStatus = null;
            Interlocked.Increment(ref version);
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            LastLiveStatus = $"Could not record a {what}. See /xllog.";
            Plugin.Log.Error(ex, $"Could not record a {what}: {json}");
        }
    }

    internal void StartImport()
    {
        if (disposed || Interlocked.CompareExchange(ref importing, 1, 0) != 0) return;
        _ = Task.Run(ImportAsync);
    }

    private async Task ImportAsync()
    {
        try
        {
            var parts = new List<string>
            {
                await ImportSourceAsync("Blackjack", blackjack == null ? null : ImportBlackjackAsync),
                await ImportSourceAsync("Scratch", ImportScratchAsync),
                await ImportSourceAsync("Wheel", wheel == null ? null : ImportWheelAsync),
                await ImportSourceAsync("Marbles", marbles == null ? null : ImportMarblesAsync),
            };
            // A finished import says nothing in the tab; the per-plugin counts go to /xllog and only failures show.
            Plugin.Log.Information("Stats import finished: " + string.Join(" | ", parts));
            LastImportStatus = null;
        }
        catch (Exception ex)
        {
            LastImportStatus = "Import failed. See /xllog.";
            Plugin.Log.Error(ex, "Stats import failed");
        }
        finally
        {
            Interlocked.Increment(ref version);
            Interlocked.Exchange(ref importing, 0);
        }
    }

    private async Task<string> ImportSourceAsync(string name, Func<Task<ImportResult>>? import)
    {
        if (import == null) return $"{name}: IPC unavailable";
        try
        {
            var result = await import().ConfigureAwait(false);
            Plugin.Log.Information($"Stats import from {name}: {result}.");
            return $"{name}: {result}";
        }
        catch (IpcNotReadyError)
        {
            return $"{name}: plugin not loaded";
        }
        catch (ObjectDisposedException)
        {
            return $"{name}: cancelled";
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"Stats import from {name} failed");
            return $"{name}: failed (see /xllog)";
        }
    }

    private async Task<ImportResult> ImportBlackjackAsync()
    {
        List<string> archives = [];
        var self = "";
        await Plugin.Framework.RunOnFrameworkThread(() => { self = Character ?? ""; archives = blackjack!.GetArchivedRoundsJson(); }).ConfigureAwait(false);
        return store.AddRange(archives.SelectMany(json => BlackjackRounds.Parse(json, live: false, self)));
    }

    private async Task<ImportResult> ImportScratchAsync()
    {
        var self = Character;
        return store.AddRange(ScratchGames.ParseArchive(await InvokeAsync(scratch.GetArchiveAsync).ConfigureAwait(false), self));
    }

    private async Task<ImportResult> ImportWheelAsync() =>
        store.AddRange(WheelGames.ParseArchive(await InvokeAsync(wheel!.GetArchiveAsync).ConfigureAwait(false)));

    /// <summary>
    /// The archive lists the account's games. Each one that is not settled yet is asked for by id, because only the detail
    /// knows what a game owes its players. A game without a detail keeps its summary row and is asked for again next time.
    /// </summary>
    private async Task<ImportResult> ImportMarblesAsync()
    {
        await marblesGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var games = MarblesGames.ParseArchive(await InvokeAsync(marbles!.GetArchiveAsync).ConfigureAwait(false), Character);
            var misses = 0;
            for (var i = 0; i < games.Count && misses < MaxMarblesMisses; i++)
            {
                var summary = games[i];
                if (store.IsSettled(GameSource.Marbles, summary.Key)) continue;
                var id = MarblesGames.GameId(summary);
                var detail = MarblesGames.ParseGame(await InvokeAsync(() => marbles!.GetGameAsync(id)).ConfigureAwait(false), summary.Host);
                if (detail?.Key == summary.Key)
                {
                    games[i] = detail;
                    misses = 0;
                }
                else misses++;
            }
            return store.AddRange(games);
        }
        finally
        {
            marblesGate.Release();
        }
    }

    /// <summary>Invokes an IPC gate on the game thread like any other IPC call and awaits its web request off-thread.</summary>
    private static async Task<string> InvokeAsync(Func<Task<string>> gate)
    {
        Task<string> result = null!;
        await Plugin.Framework.RunOnFrameworkThread(() => { result = gate(); }).ConfigureAwait(false);
        return await result.ConfigureAwait(false);
    }

    internal long TotalGames => store.Count();

    /// <summary>Empties the database. Imports can bring archived games back; live-only games are gone for good.</summary>
    internal void DeleteAll()
    {
        try
        {
            var deleted = store.Clear();
            LastDeleteStatus = $"Deleted {deleted} recorded games.";
            Plugin.Log.Information(LastDeleteStatus);
        }
        catch (Exception ex)
        {
            LastDeleteStatus = "Could not delete the recorded games. See /xllog.";
            Plugin.Log.Error(ex, "Could not clear the stats database");
        }
        Interlocked.Increment(ref version);
    }

    /// <summary>Games of the logged-in character; blackjack rounds always count, scratch, wheel and marbles only when hosted by them.</summary>
    internal StatsSummary Summarize(DateTimeOffset from, DateTimeOffset to) => store.Summarize(from, to, Character ?? "");

    internal List<GameRecord> Recent(DateTimeOffset from, DateTimeOffset to) => store.Recent(from, to, RecentLimit, Character ?? "");

    public void Dispose()
    {
        disposed = true;
        if (blackjack != null) blackjack.RoundFinished -= OnBlackjackRound;
        scratch.GameEnded -= OnScratchGame;
        if (wheel != null) wheel.GameEnded -= OnWheelGame;
        if (marbles != null) marbles.RaceEnded -= OnMarblesRace;
        // A live write in progress holds the store lock; Dispose waits for it rather than racing it.
        store.Dispose();
    }
}
