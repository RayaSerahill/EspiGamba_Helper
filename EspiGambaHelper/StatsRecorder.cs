using Dalamud.Plugin.Ipc.Exceptions;
using EspiGambaHelper.Core;

namespace EspiGambaHelper;

/// <summary>
/// Owns the local stats database, records games as SimpleBlackjack, SimpleScratch and SimpleWheel announce them,
/// and imports whatever those plugins have archived. Live events arrive on the sending plugin's thread.
/// </summary>
internal sealed class StatsRecorder : IDisposable
{
    private const int RecentLimit = 200;
    /// <summary>How far a server-side archived_at may sit from the moment a live scratch event arrived and still be that game.</summary>
    private static readonly TimeSpan ScratchArchiveWindow = TimeSpan.FromMinutes(10);

    private readonly StatsStore store;
    private readonly ScratchIpc scratch;
    private readonly BlackjackIpc? blackjack;
    private readonly WheelIpc? wheel;
    private long version;
    private int importing;
    private volatile bool disposed;

    internal string DatabasePath { get; }
    /// <summary>The logged-in character, kept current by the plugin on the game thread; null while logged out.</summary>
    internal string? Character { get; private set; }
    internal bool LiveEnabled { get; private set; }
    internal string? LastLiveStatus { get; private set; }
    /// <summary>Only set when an import failed outright; a finished import clears it.</summary>
    internal string? LastImportStatus { get; private set; }
    internal string? LastDeleteStatus { get; private set; }
    internal bool Importing => Volatile.Read(ref importing) == 1;
    /// <summary>Changes whenever rows were added, so the UI knows to re-query.</summary>
    internal long Version => Interlocked.Read(ref version);

    public StatsRecorder(string databasePath, ScratchIpc scratch, bool liveEnabled)
    {
        DatabasePath = databasePath;
        store = StatsStore.Open(databasePath);
        this.scratch = scratch;
        LiveEnabled = liveEnabled;
        blackjack = TryInit(() => new BlackjackIpc(), "SimpleBlackjack");
        wheel = TryInit(() => new WheelIpc(), "SimpleWheel");
        if (blackjack != null) blackjack.RoundFinished += OnBlackjackRound;
        scratch.GameEnded += OnScratchGame;
        if (wheel != null) wheel.GameEnded += OnWheelGame;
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

    internal void SetLiveEnabled(bool enabled)
    {
        LiveEnabled = enabled;
        LastLiveStatus = enabled ? "Live recording on." : "Live recording off.";
    }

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

    private bool Accepting(string what)
    {
        if (disposed) return false;
        if (LiveEnabled) return true;
        LastLiveStatus = $"Ignored a {what}: live recording is off.";
        return false;
    }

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
            foreach (var record in records)
            {
                var outcome = store.Add(record);
                var shown = record.Source == GameSource.Blackjack || GameHosts.Matches(record.Host, Character);
                var note = shown ? "" : record.Host.Length == 0 ? " (host unknown, hidden until an import finds it)" : $" (hosted by {record.Host}, hidden)";
                LastLiveStatus = outcome == AddOutcome.Duplicate
                    ? $"Skipped an already recorded {what} for {record.Player}."
                    : $"Recorded a {what} for {record.Player}: {GilLabel.Format(record.Profit)} gil profit{note}.";
            }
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

    /// <summary>Games of the logged-in character; blackjack rounds always count, scratch and wheel only when hosted by them.</summary>
    internal StatsSummary Summarize(DateTimeOffset from, DateTimeOffset to) => store.Summarize(from, to, Character ?? "");

    internal List<GameRecord> Recent(DateTimeOffset from, DateTimeOffset to) => store.Recent(from, to, RecentLimit, Character ?? "");

    public void Dispose()
    {
        disposed = true;
        if (blackjack != null) blackjack.RoundFinished -= OnBlackjackRound;
        scratch.GameEnded -= OnScratchGame;
        if (wheel != null) wheel.GameEnded -= OnWheelGame;
        // A live write in progress holds the store lock; Dispose waits for it rather than racing it.
        store.Dispose();
    }
}
