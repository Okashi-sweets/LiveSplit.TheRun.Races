using System;
using System.Collections.Generic;
using System.Text.Json;
using LiveSplit.Model;

namespace LiveSplit.TheRun.Races;

internal sealed class RaceEntry(string id, string gameId, string gameName, string goal, int entrants) : IRaceInfo
{
    internal static RaceEntry FromJson(string id, JsonElement race)
    {
        var game = ReadString(race, "game");
        var gameId = FirstText(ReadString(race, "gameId"), game, id);
        var gameName = FirstText(ReadString(race, "displayGame"), game, "TheRun");
        var category = FirstText(ReadString(race, "displayCategory"), ReadString(race, "category"));
        var name = ReadString(race, "customName");
        var goal = string.IsNullOrWhiteSpace(name) ? category ?? "Race" :
            category == null || category == name ? name : $"{name} ({category})";
        var entrants = race.TryGetProperty("participantCount", out var count) && count.ValueKind == JsonValueKind.Number &&
            count.TryGetInt32(out var value) ? Math.Max(0, value) : 0;
        return new RaceEntry(id, gameId, gameName, goal, entrants);
    }

    public string Id { get; } = id;
    public string GameId { get; } = gameId;
    public string GameName { get; } = gameName;
    public string Goal { get; } = goal;
    public int NumEntrants { get; } = entrants;
    public int State => 1; // LiveSplit's pending state.
    public int Finishes => 0;
    public int Forfeits => 0;
    public int Starttime => 0;
    public IEnumerable<string> LiveStreams => [];
    public bool IsParticipant(string username) => false;

    internal bool MatchesMenuEntry(RaceEntry other) =>
        Id == other.Id && GameId == other.GameId && GameName == other.GameName && Goal == other.Goal && NumEntrants == other.NumEntrants;

    internal static string ReadString(JsonElement race, string property) =>
        race.TryGetProperty(property, out var value) ? ReadStringValue(value) : null;

    internal static string ReadStringValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) { return null; }
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    private static string FirstText(string first, string second, string fallback = null) =>
        !string.IsNullOrWhiteSpace(first) ? first : !string.IsNullOrWhiteSpace(second) ? second : fallback;
}
