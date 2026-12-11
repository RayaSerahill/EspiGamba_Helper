using System.Globalization;
using System.Text.Json;

namespace EspiGambaHelper.Core;

/// <summary>Lenient readers for the JSON the gamba plugins hand over IPC. Missing or oddly typed fields degrade to defaults.</summary>
internal static class JsonFields
{
    public static bool TryGet(this JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        return false;
    }

    public static string GetString(this JsonElement element, string name, string fallback = "")
    {
        if (!element.TryGet(name, out var value)) return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? fallback,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => fallback,
        };
    }

    public static long? GetInt64(this JsonElement element, string name)
    {
        if (!element.TryGet(name, out var value)) return null;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                if (value.TryGetInt64(out var number)) return number;
                if (value.TryGetDouble(out var real) && double.IsFinite(real) && Math.Abs(real) < long.MaxValue) return (long)Math.Round(real);
                return null;
            case JsonValueKind.String:
                return long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
            default:
                return null;
        }
    }

    /// <summary>Prize lists arrive as JSON arrays, as JSON-encoded strings of arrays, or as a single label.</summary>
    public static List<string> GetLabels(this JsonElement element, string name) =>
        element.TryGet(name, out var value) ? Labels(value) : [];

    private static List<string> Labels(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                var labels = new List<string>();
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String) labels.Add(item.GetString() ?? "");
                    else if (item.ValueKind == JsonValueKind.Object)
                        labels.Add(item.GetString("label", item.GetString("value", item.GetString("name"))));
                }
                return labels;
            case JsonValueKind.String:
                var text = value.GetString() ?? "";
                if (text.TrimStart().StartsWith('['))
                {
                    try
                    {
                        using var document = JsonDocument.Parse(text);
                        return Labels(document.RootElement);
                    }
                    catch (JsonException) { }
                }
                return string.IsNullOrWhiteSpace(text) ? [] : [text];
            default:
                return [];
        }
    }

    public static DateTimeOffset? GetTimestamp(this JsonElement element, string name)
    {
        if (!element.TryGet(name, out var value)) return null;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                return value.TryGetInt64(out var number) ? UnixTime.FromSecondsOrMilliseconds(number) : null;
            case JsonValueKind.String:
                return UnixTime.TryParse(value.GetString(), out var parsed) ? parsed : null;
            default:
                return null;
        }
    }
}

public static class UnixTime
{
    /// <summary>SimpleBlackjack stamps rounds in milliseconds; the web games use seconds or ISO-8601 text.</summary>
    public static DateTimeOffset FromSecondsOrMilliseconds(long value) =>
        Math.Abs(value) >= 100_000_000_000L ? DateTimeOffset.FromUnixTimeMilliseconds(value) : DateTimeOffset.FromUnixTimeSeconds(value);

    public static bool TryParse(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            value = FromSecondsOrMilliseconds(number);
            return true;
        }
        // Timestamps without a zone come from the game servers, which store UTC.
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
    }
}

/// <summary>
/// SimpleBlackjack rounds: OnGameFinishedEx sends one round, GetStats(archive) a list. Member names come from its
/// JsonProperty attributes (Time, BetsCollected, Payouts, Players, Saved, ArchiveID, Hands), so they survive obfuscation.
/// A round keeps its millisecond Time when it is archived later, which makes Time the stable key.
/// </summary>
public static class BlackjackRounds
{
    /// <param name="host">The local character; SimpleBlackjack keeps no shared stats, so every round is this install's own.</param>
    public static List<GameRecord> Parse(string json, bool live, string host = "")
    {
        var records = new List<GameRecord>();
        if (string.IsNullOrWhiteSpace(json)) return records;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
            foreach (var round in root.EnumerateArray()) Add(records, round, live, host);
        else Add(records, root, live, host);
        return records;
    }

    private static void Add(List<GameRecord> records, JsonElement round, bool live, string host)
    {
        if (round.ValueKind != JsonValueKind.Object || round.GetInt64("Time") is not { } time || time <= 0) return;
        var players = "";
        if (round.TryGet("Players", out var list) && list.ValueKind == JsonValueKind.Array)
            players = string.Join(", ", list.EnumerateArray()
                .Where(p => p.ValueKind == JsonValueKind.String)
                .Select(p => p.GetString())
                .Where(n => !string.IsNullOrWhiteSpace(n)));
        records.Add(new GameRecord(GameSource.Blackjack, time.ToString(CultureInfo.InvariantCulture),
            UnixTime.FromSecondsOrMilliseconds(time), players,
            round.GetInt64("BetsCollected") ?? 0, round.GetInt64("Payouts") ?? 0, round.GetRawText(), live, null, host));
    }
}

/// <summary>
/// SimpleScratch games. GameEndedIPC sends {player_id, player_name, wins, total_cards, prizes_won} when a player
/// finishes a game; only the archive (GetArchiveIPC) knows price_per_card and purchased_cards, and it uses its own
/// archive_id. Live rows therefore record prizes only and get their card sales filled in when the archive is imported.
/// The archive is shared between every dealer using a theme: is_mine and dealer ("Name@World") tell whose game it is.
/// Live events name no dealer, so the host comes from the player list (GetPlayersIPC, whose entries carry dealer_name
/// and is_mine) or, once the game is ended, from the archive.
/// </summary>
public static class ScratchGames
{
    /// <summary>The player_id of a GameEndedIPC payload, or "" when it has none.</summary>
    public static string PlayerId(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.GetString("player_id") : "";
    }

    /// <summary>
    /// Host of <paramref name="playerId"/> in a GetPlayersIPC list: the character itself when the entry is flagged
    /// is_mine, otherwise its dealer_name. Null when the player is not listed.
    /// </summary>
    public static string? HostOfPlayer(string playersJson, string playerId, string? self)
    {
        if (string.IsNullOrWhiteSpace(playersJson) || playerId.Length == 0) return null;
        using var document = JsonDocument.Parse(playersJson);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGet("players", out var wrapped)) root = wrapped;
        if (root.ValueKind != JsonValueKind.Array) return null;
        foreach (var player in root.EnumerateArray())
        {
            if (player.ValueKind != JsonValueKind.Object || player.GetString("player_id") != playerId) continue;
            return Host(player, player.GetString("dealer_name", player.GetString("dealer")), self);
        }
        return null;
    }

    /// <summary>
    /// The archive row of a game announced live, for games the server has already ended: same content fingerprint and
    /// archived within <paramref name="window"/> of <paramref name="receivedAt"/>, nearest first.
    /// </summary>
    public static GameRecord? FindArchived(string archiveJson, GameRecord live, DateTimeOffset receivedAt, TimeSpan window, string? self) =>
        ParseArchive(archiveJson, self)
            .Where(entry => entry.MatchKey == live.MatchKey && (entry.PlayedAt - receivedAt).Duration() <= window)
            .MinBy(entry => (entry.PlayedAt - receivedAt).Duration());

    /// <summary>A live game with no host yet; see <see cref="HostOfPlayer"/> and <see cref="FindArchived"/>.</summary>
    public static GameRecord? ParseLive(string json, DateTimeOffset receivedAt)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var document = JsonDocument.Parse(json);
        var game = document.RootElement;
        if (game.ValueKind != JsonValueKind.Object) return null;
        var id = game.GetString("player_id");
        if (id.Length == 0) return null;
        var player = game.GetString("player_name");
        var prizes = game.GetLabels("prizes_won");
        var totalCards = game.GetInt64("total_cards") ?? 0;
        var wins = game.GetInt64("wins") ?? 0;
        return new GameRecord(GameSource.Scratch, "live:" + id, receivedAt, player, 0, GilLabel.Sum(prizes),
            game.GetRawText(), true, MatchKey(player, totalCards, wins, prizes.Count));
    }

    /// <param name="self">The local character; archive rows flagged is_mine belong to it even when their dealer text differs.</param>
    public static List<GameRecord> ParseArchive(string json, string? self = null)
    {
        var records = new List<GameRecord>();
        if (string.IsNullOrWhiteSpace(json)) return records;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGet("archive", out var wrapped)) root = wrapped;
        if (root.ValueKind != JsonValueKind.Array) return records;
        foreach (var entry in root.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var id = entry.GetString("archive_id", entry.GetString("id"));
            if (id.Length == 0 || entry.GetTimestamp("archived_at") is not { } playedAt) continue;
            var stats = entry.TryGet("stats", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : entry;
            var player = entry.GetString("player_name");
            var prizes = stats.GetLabels("prizes_won");
            var totalCards = stats.GetInt64("total_cards") ?? 0;
            var wins = stats.GetInt64("wins") ?? 0;
            var collected = (stats.GetInt64("price_per_card") ?? 0) * (stats.GetInt64("purchased_cards") ?? 0);
            records.Add(new GameRecord(GameSource.Scratch, "archive:" + id, playedAt, player, collected, GilLabel.Sum(prizes),
                entry.GetRawText(), false, MatchKey(player, totalCards, wins, prizes.Count), Host(entry, entry.GetString("dealer"), self)));
        }
        return records;
    }

    private static string Host(JsonElement entry, string dealer, string? self) =>
        entry.TryGet("is_mine", out var mine) && mine.ValueKind == JsonValueKind.True && !string.IsNullOrWhiteSpace(self) ? self : dealer;

    public static string MatchKey(string player, long totalCards, long wins, int prizeCount) =>
        $"{player.Trim().ToLowerInvariant()}|{totalCards}|{wins}|{prizeCount}";

    /// <summary>Host of a stored row, read back from its raw payload (used to fill the host column of older databases).</summary>
    public static string HostFromDetails(string details)
    {
        if (string.IsNullOrWhiteSpace(details)) return "";
        using var document = JsonDocument.Parse(details);
        return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.GetString("dealer", document.RootElement.GetString("dealer_name")) : "";
    }
}

/// <summary>
/// SimpleWheel games. GameEndedIPC sends {game_uuid, player_name, player_homeworld, host_name, theme, preset, max_spins,
/// spins_paid, spins_used, spin_cost, prizes_won} after the last spin; the archive rows use {id, host_name,
/// player_nickname, theme, spins, spins_paid, spin_cost, preset, created_at, prizes}. Gil collected is spin_cost times
/// the spins paid for (all spins when spins_paid is 0), matching SimpleWheel's own archive totals. host_name is the
/// hosting dealer's character name in live events and archive rows alike; both list every dealer who shares the theme.
/// </summary>
public static class WheelGames
{
    public static GameRecord? ParseLive(string json, DateTimeOffset receivedAt)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var document = JsonDocument.Parse(json);
        var game = document.RootElement;
        if (game.ValueKind != JsonValueKind.Object) return null;
        var id = game.GetString("game_uuid");
        if (id.Length == 0) return null;
        var player = game.GetString("player_name");
        var host = game.GetString("host_name");
        var maxSpins = game.GetInt64("max_spins") ?? 0;
        var spinCost = game.GetInt64("spin_cost") ?? 0;
        var prizes = game.GetLabels("prizes_won");
        return new GameRecord(GameSource.Wheel, "live:" + id, receivedAt, player,
            Collected(spinCost, game.GetInt64("spins_paid") ?? 0, maxSpins), GilLabel.Sum(prizes),
            game.GetRawText(), true, MatchKey(player, host, maxSpins, spinCost, prizes.Count), host);
    }

    public static List<GameRecord> ParseArchive(string json)
    {
        var records = new List<GameRecord>();
        if (string.IsNullOrWhiteSpace(json)) return records;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array) return records;
        foreach (var entry in root.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var id = entry.GetString("id", entry.GetString("game_uuid"));
            if (id.Length == 0) continue;
            if ((entry.GetTimestamp("created_at") ?? entry.GetTimestamp("archived_at")) is not { } playedAt) continue;
            var player = entry.GetString("player_nickname", entry.GetString("player_name"));
            var host = entry.GetString("host_name");
            var maxSpins = entry.GetInt64("spins") ?? entry.GetInt64("max_spins") ?? 0;
            var spinCost = entry.GetInt64("spin_cost") ?? 0;
            var prizes = entry.TryGet("prizes", out _) ? entry.GetLabels("prizes") : entry.GetLabels("prizes_won");
            records.Add(new GameRecord(GameSource.Wheel, "archive:" + id, playedAt, player,
                Collected(spinCost, entry.GetInt64("spins_paid") ?? 0, maxSpins), GilLabel.Sum(prizes),
                entry.GetRawText(), false, MatchKey(player, host, maxSpins, spinCost, prizes.Count), host));
        }
        return records;
    }

    public static string HostFromDetails(string details)
    {
        if (string.IsNullOrWhiteSpace(details)) return "";
        using var document = JsonDocument.Parse(details);
        return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.GetString("host_name") : "";
    }

    private static long Collected(long spinCost, long spinsPaid, long maxSpins) =>
        Math.Max(0, spinCost) * Math.Max(0, spinsPaid > 0 ? spinsPaid : maxSpins);

    public static string MatchKey(string player, string host, long maxSpins, long spinCost, int prizeCount) =>
        $"{player.Trim().ToLowerInvariant()}|{host.Trim().ToLowerInvariant()}|{maxSpins}|{spinCost}|{prizeCount}";
}

/// <summary>
/// SimpleMarbles games. A game is a session of races or one tournament and is recorded as a single row. RaceEnded only
/// says {game_id, race_number, track, pot, winner, entries}, so the gil comes from the archive: GetArchiveIPC lists one
/// summary per game {game_id, created_at, final_status, total_players, total_taken, total_payouts, creator_name,
/// creator_world, mine} and GetGameArchiveIPC(game_id) returns its detail {game_id, created_at, final_status,
/// dealer_name, dealer_homeworld, totals{players, total_taken, total_payouts}, players[{name, spent, winnings, owed,
/// paid}], races[{finished_at}]}. total_payouts only counts gil already handed over, so a prize that is still owed
/// would look like profit. The detail's owed (winnings and refunds) is what the game costs the dealer, which is why a
/// row stays live until the detail of the ended game has settled it.
/// </summary>
public static class MarblesGames
{
    private const string KeyPrefix = "game:";

    public static string Key(string gameId) => KeyPrefix + gameId;

    /// <summary>The game_id a marbles row is stored under.</summary>
    public static string GameId(GameRecord game) =>
        game.Key.StartsWith(KeyPrefix, StringComparison.Ordinal) ? game.Key[KeyPrefix.Length..] : "";

    /// <summary>The game_id of a RaceEnded payload, or "" when it has none.</summary>
    public static string RaceGameId(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.GetString("game_id") : "";
    }

    /// <summary>
    /// The games of a GetArchiveIPC list that this account's characters made (mine), without the lobbies nobody joined.
    /// The list shows every dealer's games. All rows are live: a summary cannot tell a prize that is owed from profit.
    /// </summary>
    /// <param name="self">The local character, host of a game flagged mine that names no creator.</param>
    public static List<GameRecord> ParseArchive(string json, string? self = null)
    {
        var records = new List<GameRecord>();
        if (string.IsNullOrWhiteSpace(json)) return records;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGet("games", out var wrapped)) root = wrapped;
        if (root.ValueKind != JsonValueKind.Array) return records;
        foreach (var entry in root.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (!entry.TryGet("mine", out var mine) || mine.ValueKind != JsonValueKind.True) continue;
            var id = entry.GetString("game_id");
            if (id.Length == 0 || entry.GetTimestamp("created_at") is not { } playedAt) continue;
            var players = entry.GetInt64("total_players") ?? 0;
            var collected = Gil(entry, "total_taken");
            var paidOut = Gil(entry, "total_payouts");
            if (players <= 0 && collected == 0 && paidOut == 0) continue;
            records.Add(new GameRecord(GameSource.Marbles, Key(id), playedAt, PlayerCount(players), collected, paidOut,
                entry.GetRawText(), true, null, Host(entry.GetString("creator_name"), entry.GetString("creator_world"), self ?? "")));
        }
        return records;
    }

    /// <summary>
    /// One game from its GetGameArchiveIPC detail, null for "{}" (SimpleMarbles' answer when it has nothing). Gil paid
    /// out is the most of what the players are owed, what they won and what was handed over, which all agree once
    /// everybody is paid. The row is live until the game has ended and is dated by its last finished race, so a long
    /// evening stays inside a rolling timeframe while it is being played.
    /// </summary>
    /// <param name="host">Used when the detail names no dealer.</param>
    public static GameRecord? ParseGame(string json, string host = "")
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var document = JsonDocument.Parse(json);
        var game = document.RootElement;
        if (game.ValueKind != JsonValueKind.Object) return null;
        var id = game.GetString("game_id");
        if (id.Length == 0 || game.GetTimestamp("created_at") is not { } playedAt) return null;
        if (game.TryGet("races", out var races) && races.ValueKind == JsonValueKind.Array)
            foreach (var race in races.EnumerateArray())
                if (race.GetTimestamp("finished_at") is { } finishedAt && finishedAt > playedAt) playedAt = finishedAt;
        var names = new List<string>();
        long spent = 0, winnings = 0, owed = 0;
        if (game.TryGet("players", out var players) && players.ValueKind == JsonValueKind.Array)
            foreach (var player in players.EnumerateArray())
            {
                var name = player.GetString("name").Trim();
                if (name.Length > 0) names.Add(name);
                spent += Gil(player, "spent");
                winnings += Gil(player, "winnings");
                owed += Gil(player, "owed");
            }
        var totals = game.TryGet("totals", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : game;
        var status = game.GetString("final_status");
        return new GameRecord(GameSource.Marbles, Key(id), playedAt,
            names.Count > 0 ? string.Join(", ", names) : PlayerCount(totals.GetInt64("players") ?? 0),
            totals.GetInt64("total_taken") is { } taken ? Math.Max(0, taken) : spent,
            Math.Max(owed, Math.Max(winnings, Gil(totals, "total_payouts"))),
            game.GetRawText(), status.Length == 0 || status.Equals("active", StringComparison.OrdinalIgnoreCase), null,
            Host(game.GetString("dealer_name"), game.GetString("dealer_homeworld"), host));
    }

    private static long Gil(JsonElement element, string name) => Math.Max(0, element.GetInt64(name) ?? 0);

    private static string PlayerCount(long players) => players == 1 ? "1 player" : $"{players} players";

    private static string Host(string name, string world, string fallback) =>
        string.IsNullOrWhiteSpace(name) ? fallback : string.IsNullOrWhiteSpace(world) ? name.Trim() : $"{name.Trim()}@{world.Trim()}";
}
