using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>The settings that the button "Make changes" can change. Switches are 0 or 1.</summary>
[JsonConverter(typeof(StringEnumConverter))]
public enum StutterSetting { ViewDistance, OptimizeRam, Shadows, Ssao, ChunkLimiter, RestIdleChunkThread, LoadHandbookLazily, NarrowHandbookPages }

public sealed class StutterChange
{
    public StutterSetting What;
    public int From, To;
}

/// <summary>Makes the changes that a report suggests, and takes them back. What was there before is saved first.</summary>
/// <param name="file">Where that is kept.</param>
internal sealed class StutterChanges(string file, Func<StutterSetting, int> read, Action<StutterSetting, int> write)
{
    /// <summary>Whether something was applied that hasn't been taken back.</summary>
    public bool CanUndo => File.Exists(file);

    const string Again = "Run the test again to compare.";

    /// <summary>For the window.</summary>
    public string Apply(List<StutterChange> suggested)
    {
        if (suggested.Count == 0) return "The last report has nothing that can be changed automatically.";
        var text = new StringBuilder();
        List<StutterChange> before, wanted = [], done = [];
        foreach (var change in suggested)
        {
            if (Read(change.What, text) is not { } now) continue;
            if (now == change.To) text.AppendLine($"{Name(change.What)}: already {Value(change.What, now)}");
            else if (now != change.From) text.AppendLine($"{Name(change.What)}: left at {Value(change.What, now)}, because you have changed it since the report");
            else wanted.Add(change);
        }
        try
        {
            before = Saved();
            if (wanted.Count > 0) Save(Merged(before, wanted)); // first, so that they can be taken back whatever happens
        }
        catch (Exception e) when (IsOfFile(e)) { return CompatTalk.Safe($"{text}Nothing was changed, because {Path.GetFileName(file)} in the folder MikeFix can't be read or written: {e.Message}"); }

        foreach (var change in wanted)
            if (Write(change.What, change.From, change.To, change.To, text) is { } now) done.Add(new() { What = change.What, From = change.From, To = now });
        try
        {
            // One that failed must not be taken back later: by then it may be the player's own choice. And what an earlier time has saved for it counts again.
            if (wanted.Any(w => !done.Any(d => d.What == w.What && d.To == w.To))) Save(Merged(before, done));
        }
        catch (Exception e) when (IsOfFile(e)) { text.AppendLine($"{Path.GetFileName(file)} couldn't be written, so look at these settings again after \"Undo changes\": {e.Message}"); }
        text.AppendLine(done.Count == 0 ? "Nothing was changed." : $"{(done.All(d => CountsAtOnce(d.What)) ? Again : "Leave the world and join it again. Then run the test again to compare.")} To put it all back: \"Undo changes\"");
        return CompatTalk.Safe(text.ToString().TrimEnd());
    }

    /// <summary>Everything that was applied since the last time. What the player has changed since then stays.</summary>
    public string Undo()
    {
        var text = new StringBuilder();
        try
        {
            var saved = Saved();
            if (saved.Count == 0) return "There is nothing to put back.";
            var left = new List<StutterChange>();
            foreach (var change in saved)
            {
                if (Read(change.What, text) is not { } now) left.Add(change);
                else if (now == change.From) continue;
                else if (now != change.To) text.AppendLine($"{Name(change.What)}: left at {Value(change.What, now)}, because you have changed it since");
                else if (Write(change.What, now, change.From, now, text) is not { } after) left.Add(change);
                else if (after != change.From) left.Add(new() { What = change.What, From = change.From, To = after });
            }
            Save(left);
            if (text.Length == 0) text.Append("It is all as it was before already.");
        }
        catch (Exception e) when (IsOfFile(e)) { text.AppendLine($"{Path.GetFileName(file)} in the folder MikeFix can't be read or written: {e.Message}"); }
        return CompatTalk.Safe(text.ToString().TrimEnd());
    }

    static bool IsOfFile(Exception e) => e is IOException or UnauthorizedAccessException or JsonException;

    int? Read(StutterSetting what, StringBuilder text)
    {
        try { return read(what); }
        catch (Exception e)
        {
            text.AppendLine($"{Name(what)}: couldn't be read: {e.Message}");
            return null;
        }
    }

    /// <summary>What it is now, or null if it is still what it was.</summary>
    /// <param name="unknown">What counts if it fails and can't be read either: whatever keeps it in the list of what can be put back.</param>
    int? Write(StutterSetting what, int from, int to, int unknown, StringBuilder text)
    {
        int now = to;
        string problem = "";
        try { write(what, to); }
        catch (Exception e)
        {
            problem = e.Message;
            // It may have failed after the change.
            try { now = read(what); } catch (Exception) { now = unknown; }
            if (now == from)
            {
                text.AppendLine($"{Name(what)}: couldn't be changed: {problem}");
                return null;
            }
        }
        text.AppendLine($"{Name(what)}: {Value(what, from)} to {Value(what, now)}{(CountsAtOnce(what) ? "" : ", from the next time you join a world")}{(problem == "" ? "" : $", but with an error, so better restart the game: {problem}")}");
        return now;
    }

    /// <summary>A setting that is changed a second time goes back to what it was before the first, unless the player has set it in between.</summary>
    static List<StutterChange> Merged(List<StutterChange> before, List<StutterChange> now) =>
    [
        .. before.Where(b => now.All(n => n.What != b.What)),
        .. now.Select(n => new StutterChange { What = n.What, To = n.To, From = before.Find(b => b.What == n.What && b.To == n.From)?.From ?? n.From }),
    ];

    List<StutterChange> Saved()
    {
        if (!File.Exists(file)) return [];
        var saved = JsonConvert.DeserializeObject<List<StutterChange>>(File.ReadAllText(file));
        return AreWhole(saved) ? saved! : throw new JsonSerializationException("it isn't whole, or from another version of MikeFix. Without that file, this works again, but then the old values are gone");
    }

    /// <summary>Whether a list from a file can be used.</summary>
    internal static bool AreWhole(List<StutterChange>? changes) => changes != null && changes.All(c => c != null && Enum.IsDefined(c.What));

    /// <summary>In one step, so that a crash can't leave half a file. None is as good as no file.</summary>
    void Save(List<StutterChange> changes)
    {
        if (changes.Count == 0)
        {
            if (File.Exists(file)) File.Delete(file);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file + ".new", JsonConvert.SerializeObject(changes, Formatting.Indented));
        File.Move(file + ".new", file, overwrite: true);
    }

    static bool CountsAtOnce(StutterSetting what) => what is StutterSetting.ViewDistance or StutterSetting.Shadows or StutterSetting.Ssao or StutterSetting.ChunkLimiter;

    static string Name(StutterSetting what) => what switch
    {
        StutterSetting.ViewDistance => "View Distance",
        StutterSetting.OptimizeRam => "Optimize RAM",
        StutterSetting.Ssao => "SSAO",
        StutterSetting.ChunkLimiter => "chunkVerticesUploadRateLimiter",
        _ => what.ToString(),
    };

    static string Value(StutterSetting what, int value) => what switch
    {
        StutterSetting.OptimizeRam when value is 1 or 2 => value == 1 ? "\"Optimize somewhat\"" : "the strongest level",
        StutterSetting.RestIdleChunkThread or StutterSetting.LoadHandbookLazily or StutterSetting.NarrowHandbookPages => value == 0 ? "off" : "on",
        _ => value.ToString(),
    };

    // --- In the game

    public static StutterChanges InGame(ClientMain game, string file, string config) => new(file, what => Read(what, config), (what, value) => Set(game, what, value, config));

    static int Read(StutterSetting what, string config) => what switch
    {
        StutterSetting.ViewDistance => ClientSettings.ViewDistance,
        StutterSetting.OptimizeRam => ClientSettings.OptimizeRamMode,
        StutterSetting.Shadows => ClientSettings.ShadowMapQuality,
        StutterSetting.Ssao => ClientSettings.SSAOQuality,
        StutterSetting.ChunkLimiter => ClientSettings.ChunkVerticesUploadRateLimiter,
        StutterSetting.RestIdleChunkThread => ConfigStore.Read(config).RestIdleChunkThread ? 1 : 0,
        StutterSetting.LoadHandbookLazily => ConfigStore.Read(config).LoadHandbookLazily ? 1 : 0,
        StutterSetting.NarrowHandbookPages => ConfigStore.Read(config).NarrowHandbookPages ? 1 : 0,
        _ => throw new ArgumentOutOfRangeException(nameof(what)),
    };

    /// <summary>As the menu of the game does it. The game saves its own settings by itself.</summary>
    static void Set(ClientMain game, StutterSetting what, int value, string config)
    {
        switch (what)
        {
            case StutterSetting.ViewDistance: ClientSettings.ViewDistance = value; break;
            case StutterSetting.OptimizeRam: ClientSettings.OptimizeRamMode = value; return;
            case StutterSetting.Shadows:
                ClientSettings.ShadowMapQuality = value;
                ScreenManager.Platform.RebuildFrameBuffers();
                ShaderRegistry.ReloadShaders();
                game.eventManager?.TriggerReloadShaders();
                break;
            case StutterSetting.Ssao: ClientSettings.SSAOQuality = value; break; // the game does the rest when that changes
            case StutterSetting.ChunkLimiter: ClientSettings.ChunkVerticesUploadRateLimiter = value; return;
            case StutterSetting.RestIdleChunkThread: ConfigStore.Change(config, c => c.RestIdleChunkThread = value != 0); return;
            case StutterSetting.LoadHandbookLazily: ConfigStore.Change(config, c => c.LoadHandbookLazily = value != 0); return;
            case StutterSetting.NarrowHandbookPages: ConfigStore.Change(config, c => c.NarrowHandbookPages = value != 0); return;
            default: throw new ArgumentOutOfRangeException(nameof(what));
        }
        ClientSettings.GraphicsPresetId = GraphicsPreset.Custom.PresetId; // it no longer is one of the others
    }
}
