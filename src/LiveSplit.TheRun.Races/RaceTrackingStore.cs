using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace LiveSplit.TheRun.Races;

internal sealed class TrackedRace(string id, string username)
{
    internal string Id { get; } = id;
    internal string Username { get; } = username;
}

internal sealed class RaceTrackingStore(string path)
{
    internal TrackedRace Load()
    {
        try
        {
            if (!File.Exists(path)) { return null; }
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var id = RaceEntry.ReadString(root, "raceId");
                var username = RaceEntry.ReadString(root, "username");
                if (RaceSession.HasRaceId(id) && SessionClient.IsUsername(username)) { return new TrackedRace(id, username); }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("Tracking.Read", error);
#endif
            Trace.TraceWarning("Could not read TheRun race tracking state ({0}).", error.GetType().Name);
        }
        return null;
    }

    internal void Save(TrackedRace race)
    {
        var temporary = path + ".tmp";
        try
        {
            if (race == null)
            {
                File.Delete(path);
                File.Delete(temporary);
                return;
            }
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var data = JsonSerializer.SerializeToUtf8Bytes(new { raceId = race.Id, username = race.Username });
                stream.Write(data, 0, data.Length);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(path)) { File.Replace(temporary, path, null); }
            else { File.Move(temporary, path); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
#if RACE_DIAGNOSTIC
            RaceDiagnosticLog.Error("Tracking.Write", error);
#endif
            Trace.TraceWarning("Could not save TheRun race tracking state ({0}).", error.GetType().Name);
        }
    }
}
