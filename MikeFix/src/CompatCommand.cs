using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace MikeFix;

/// <summary>What "mikefix compat" answers: which mods features make way for on this side, and how to have them ignored. Doesn't change anything in the running world.</summary>
/// <param name="path">The settings file.</param>
/// <param name="command">How the command is called on this side, for the texts.</param>
/// <param name="dedicated">On a server without a player's own client.</param>
/// <param name="multiplayer">Whether the other side has settings of its own.</param>
internal sealed class CompatTalk(string path, string command, bool dedicated, bool multiplayer)
{
    /// <summary>The mods listed so far, so that each keeps its number when more turn up.</summary>
    static readonly List<string> numbers = [];

    public static void WorldStarts()
    {
        lock (numbers) numbers.Clear();
    }

    sealed record Mod(string Key, string Title, string[] Names, OtherMods.Finding[] Found);

    static IEnumerable<Mod> Mods() => OtherMods.Findings.Where(f => IsOn(f.Feature)).GroupBy(f => OtherMods.ModOf(f.Assembly)?.Id ?? f.Owner).Select(g =>
    {
        var mod = g.Select(f => OtherMods.ModOf(f.Assembly)).FirstOrDefault(m => m != null);
        return new Mod(g.Key, mod == null ? g.Key : $"{mod.Name} {mod.Version}".Trim(), [.. g.Select(f => f.Owner).Prepend(g.Key).Distinct(StringComparer.OrdinalIgnoreCase)],
            [.. g.OrderBy(f => f.Feature, StringComparer.Ordinal).ThenBy(f => f.Method, StringComparer.Ordinal)]);
    }).OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase);

    static bool IsOn(string feature) => typeof(MikeFixConfig).GetField(feature)?.GetValue(MF.Config) is not false;

    static int NumberOf(string key)
    {
        lock (numbers)
        {
            if (!numbers.Contains(key)) numbers.Add(key);
            return numbers.IndexOf(key) + 1;
        }
    }

    string From => dedicated ? "from the next start of the server" : "from the next time you join a world";

    public string Show()
    {
        var mods = Mods().Select(m => (Mod: m, Number: NumberOf(m.Key))).OrderBy(m => m.Number).ToList();
        var text = new StringBuilder();
        List("MikeFix makes way for these mods here:", OtherMods.Answer.InTheWay, f => OtherMods.Ignorable(f.Feature) == null ? "can't be ignored, a mistake could do lasting harm" : "can be ignored");
        List("Ignored, as you chose:", OtherMods.Answer.Ignored, _ => "stays on");
        var fine = mods.Where(m => m.Mod.Found.Any(f => f.Answer == OtherMods.Answer.Checked)).Select(m => m.Mod.Title).ToList();
        if (fine.Count > 0) text.Append("Checked, works together: ").AppendLine(string.Join(", ", fine));
        if (text.Length == 0) text.AppendLine("MikeFix makes way for no other mod here so far.");
        try
        {
            var saved = Entries(ConfigStore.Read(path));
            if (!saved.SequenceEqual(Entries(MF.Config))) text.AppendLine($"Saved {From}: {(saved.Length == 0 ? "nothing is ignored" : "ignored are " + string.Join(", ", saved))}");
        }
        catch (Exception e) { text.AppendLine($"mikefix.json can't be read: {e.Message}"); }
        text.AppendLine("More can turn up while playing, as some features only look when they are first used.");
        if (mods.Any(m => m.Mod.Found.Any(f => f.Answer == OtherMods.Answer.InTheWay && OtherMods.Ignorable(f.Feature) != null))) text.AppendLine($"To ignore one: {command} ignore <number>");
        if (mods.Any(m => m.Mod.Found.Any(f => f.Answer == OtherMods.Answer.Ignored))) text.AppendLine($"To undo that: {command} restore <number>");
        return Finish(text);

        void List(string title, OtherMods.Answer answer, System.Func<OtherMods.Finding, string> about)
        {
            var these = mods.Where(m => m.Mod.Found.Any(f => f.Answer == answer)).ToList();
            if (these.Count == 0) return;
            text.AppendLine(title);
            foreach (var (mod, number) in these)
            {
                text.AppendLine($" {number}. {mod.Title}{(mod.Title.StartsWith(mod.Key, StringComparison.OrdinalIgnoreCase) ? "" : $" ({mod.Key})")}");
                foreach (var one in mod.Found.Where(f => f.Answer == answer).GroupBy(f => f.Feature)) text.AppendLine($"    {one.Key}: {about(one.First())} ({string.Join(", ", one.Select(f => f.Method).Distinct())})");
            }
        }
    }

    public string Ignore(string? words)
    {
        if (Understand(words, "ignore", out var mod, out var feature, out bool sure) is { } problem) return problem;
        if (feature != null && OtherMods.Ignorable(feature) == null) return Safe($"{feature} can't ignore other mods: a mistake there could do lasting harm.");
        var affected = mod!.Found.Where(f => f.Answer != OtherMods.Answer.Checked && OtherMods.Ignorable(f.Feature) != null && (feature == null || f.Feature == feature)).Select(f => f.Feature).Distinct().ToList();
        if (affected.Count == 0)
        {
            return Safe(mod.Found.All(f => f.Answer == OtherMods.Answer.Checked) ? $"{mod.Title} has been checked and works together with MikeFix. There is nothing to ignore."
                : $"{mod.Title} can't be ignored{(feature == null ? "" : " for " + feature)}: {(feature == null ? "what makes way for it could do lasting harm." : "that doesn't make way for it.")}");
        }
        if (!sure)
        {
            var text = new StringBuilder();
            text.AppendLine($"Nobody has checked whether MikeFix works together with what {mod.Title} changes. If it doesn't:");
            foreach (var one in affected) text.AppendLine($" {one}: {OtherMods.Ignorable(one)!.Risk}");
            if (feature == null) text.AppendLine("This also counts for other parts of crafting, the handbook and the help for building where the mod turns up later.");
            text.AppendLine($"{command} restore {NumberOf(mod.Key)} undoes it. To go ahead: {command} ignore {NumberOf(mod.Key)}{(feature == null ? "" : " " + feature)} confirm");
            return Finish(text);
        }
        return Use(mod, feature, affected);
    }

    /// <summary>Saves that a feature, or all that can (null), takes no notice of a mod.</summary>
    string Use(Mod mod, string? feature, IEnumerable<string> affected)
    {
        string entry = feature == null ? mod.Key : mod.Key + ":" + feature;
        if (Save(old => Covers(old, mod.Names, feature) ? old : [.. old.Where(e => feature != null || !IsFor(e, mod.Names, null)), entry]) is { } failed) return failed;
        var text = new StringBuilder();
        text.AppendLine($"Saved. {mod.Title} is ignored{(feature == null ? "" : " by " + feature)} {From}.");
        if (multiplayer && affected.Any(f => OtherMods.Ignorable(f)!.BothSides))
        {
            text.AppendLine(dedicated ? "The game of each player does this too. Players can have the mod ignored there with .mikefix compat"
                : "In multiplayer the server does this too. An admin has to have the mod ignored there with /mikefix compat");
        }
        return Finish(text);
    }

    public string Restore(string? words)
    {
        if (Understand(words, "restore", out var mod, out var feature, out _) is { } problem) return problem;
        bool any = false, whole = false;
        if (Save(old =>
        {
            whole = feature != null && old.Any(e => IsFor(e, mod!.Names, null) && OtherMods.Split(e).Feature == null);
            var left = old.Where(e => !IsFor(e, mod!.Names, feature)).ToArray();
            any = left.Length != old.Length;
            return left;
        }) is { } failed) return failed;
        if (whole && !any) return Safe($"All of {mod!.Title} is ignored, not only for {feature}, so nothing has changed. {command} restore {NumberOf(mod.Key)} undoes that, then features can be ignored one by one.");
        return Safe(any ? $"Saved. {feature ?? "MikeFix"} makes way for {mod!.Title} again {From}." : $"{mod!.Title}{(feature == null ? "" : " for " + feature)} isn't in IgnorePatchesFrom, so nothing has changed.");
    }

    /// <summary>What a window about other mods says before anything was changed.</summary>
    public string Hint => Mods().Any(m => m.Found.Any(f => f.Answer != OtherMods.Answer.Checked))
        ? "These features of MikeFix step aside for a mod." + (Switchable ? $" Switch one on to use it anyway. Changes count {From}." : "")
        : "MikeFix steps aside for no mod here so far. More can turn up while you play.";

    /// <summary>Stands above the list. Null if nothing in it can be switched.</summary>
    public string? Notice => Switchable ? "The below mods are untested. By bypassing the safety-off switch you could cause instability. If you're experiencing a crash disable these first." : null;

    static bool Switchable => Mods().Any(m => m.Found.Any(f => f.Answer != OtherMods.Answer.Checked && OtherMods.Ignorable(f.Feature) != null));

    /// <summary>For the window: each feature that makes way for a mod, switched on if that mod is ignored. Goes by the file, as what is in use doesn't change.</summary>
    /// <param name="say">Is told what came of a change.</param>
    public List<SwitchWindow.Row> Rows(Action<string> say)
    {
        var saved = Entries(ConfigStore.Read(path));
        var rows = new List<SwitchWindow.Row>();
        foreach (var mod in Mods())
        {
            var features = mod.Found.Where(f => f.Answer != OtherMods.Answer.Checked).Select(f => f.Feature).Distinct().ToList();
            if (features.Count == 0) continue;
            rows.Add(new(Safe(mod.Title)));
            foreach (string feature in features)
            {
                if (OtherMods.Ignorable(feature) == null)
                {
                    rows.Add(new(Safe($"{feature} (always steps aside)"), Note: true, About: SettingTexts.For(feature)));
                    continue;
                }
                rows.Add(new(feature, Covers(saved, mod.Names, feature), on =>
                {
                    say(on ? Use(mod, feature, [feature]) : MakeWay(mod, feature));
                    try { return Covers(Entries(ConfigStore.Read(path)), mod.Names, feature); }
                    catch (Exception) { return !on; }
                }, About: SettingTexts.For(feature)));
            }
        }
        var fine = Mods().Where(m => m.Found.All(f => f.Answer == OtherMods.Answer.Checked)).ToList();
        if (fine.Count > 0) rows.Add(new("Checked, works together"));
        rows.AddRange(fine.Select(m => new SwitchWindow.Row(Safe(m.Title), Note: true)));
        return rows;
    }

    /// <summary>Also if all of the mod is ignored: then its other features stay so, one by one.</summary>
    string MakeWay(Mod mod, string feature) => Save(old =>
    {
        bool Whole(string e) => IsFor(e, mod.Names, null) && OtherMods.Split(e).Feature == null;
        string[] left = [.. old.Where(e => !Whole(e) && !IsFor(e, mod.Names, feature))];
        if (!old.Any(Whole)) return left;
        return [.. left, .. Mods().Where(m => m.Key == mod.Key).SelectMany(m => m.Found).Where(f => f.Answer != OtherMods.Answer.Checked).Select(f => f.Feature).Distinct().Where(f => f != feature && OtherMods.Ignorable(f) != null && !Covers(left, mod.Names, f)).Select(f => mod.Key + ":" + f)];
    }) ?? Safe($"Saved. {feature} steps aside for {mod.Title} again {From}.");

    static string[] Entries(MikeFixConfig config) => [.. (config.IgnorePatchesFrom ?? []).Where(e => !string.IsNullOrWhiteSpace(e))];

    static bool Covers(string[] entries, string[] names, string? feature) => entries.Any(e => IsFor(e, names, null) && (OtherMods.Split(e).Feature is not { } only || only == feature));

    /// <param name="feature">Null for all of the mod's entries.</param>
    static bool IsFor(string entry, string[] names, string? feature) =>
        OtherMods.Split(entry) is var (name, only) && names.Contains(name, StringComparer.OrdinalIgnoreCase) && (feature == null || only == feature);

    string? Save(System.Func<string[], string[]> change)
    {
        try
        {
            ConfigStore.Change(path, config => config.IgnorePatchesFrom = change(Entries(config)));
            return null;
        }
        catch (Exception e) { return Safe($"Nothing has changed, because mikefix.json can't be read or written: {e.Message}"); }
    }

    /// <summary>"3", "toolsmith SpeedUpCrafting", "3 confirm". Names may have spaces in them.</summary>
    /// <returns>What to answer if that is no mod from the list.</returns>
    string? Understand(string? words, string what, out Mod? mod, out string? feature, out bool sure)
    {
        var parts = (words ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        (mod, feature, sure) = (null, null, false);
        if (parts.Count > 1 && parts[^1].Equals("confirm", StringComparison.OrdinalIgnoreCase))
        {
            sure = true;
            parts.RemoveAt(parts.Count - 1);
        }
        if (parts.Count > 1 && OtherMods.FeatureNamed(parts[^1]) is { } named)
        {
            feature = named;
            parts.RemoveAt(parts.Count - 1);
        }
        string name = string.Join(' ', parts);
        if (name == "") return Safe($"Which one? {command} {what} <number>. {command} shows the list.");
        string? key = null;
        if (int.TryParse(name, out int number)) lock (numbers) key = number > 0 && number <= numbers.Count ? numbers[number - 1] : null;
        mod = Mods().FirstOrDefault(m => m.Key == key) ?? Mods().FirstOrDefault(m => m.Names.Contains(name, StringComparer.OrdinalIgnoreCase));
        if (mod == null) return Safe($"\"{name}\" isn't in the list. {command} shows it.");
        return null;
    }

    static string Finish(StringBuilder text) => Safe(text.ToString().TrimEnd());

    /// <summary>The chat takes angle brackets for formatting. Curly ones stand for a value in the game's texts: with something like {p0:a} in it, the client crashes, and the console shows nothing.</summary>
    internal static string Safe(string text) => text.Replace('<', '(').Replace('>', ')').Replace('{', '(').Replace('}', ')');
}

internal static class CompatCommands
{
    public static void Add(ICoreAPI api, string path)
    {
        if (!MF.Config.CompatCommand) return;
        bool dedicated = api is ICoreServerAPI { Server.IsDedicated: true };
        var talk = new CompatTalk(path, api.Side == EnumAppSide.Server ? "/mikefix compat" : ".mikefix compat", dedicated, dedicated || api is ICoreClientAPI { IsSinglePlayer: false });
        var words = api.ChatCommands.Parsers;
        var compat = Root(api).BeginSubCommand("compat").WithDescription("Lists the mods that features of MikeFix make way for").HandleWith(_ => TextCommandResult.Success(api is ICoreClientAPI capi ? InWindow(capi, talk) : talk.Show()));
        if (api.Side == EnumAppSide.Server) // the window has switches for it
        {
            compat.BeginSubCommand("ignore").WithDescription("Don't make way for a mod").WithArgs(words.OptionalAll("mod")).HandleWith(args => TextCommandResult.Success(talk.Ignore(args[0] as string))).EndSubCommand()
                .BeginSubCommand("restore").WithDescription("Make way for it again").WithArgs(words.OptionalAll("mod")).HandleWith(args => TextCommandResult.Success(talk.Restore(args[0] as string))).EndSubCommand();
        }
        compat.EndSubCommand();
    }

    /// <returns>For the chat. Null if the window says it.</returns>
    static string? InWindow(ICoreClientAPI capi, CompatTalk talk)
    {
        var window = new SwitchWindow(capi, "MikeFix and other mods");
        try { SwitchWindow.Open(capi, window, talk.Rows(window.Say), talk.Hint, talk.Notice); }
        catch (Exception e) { return CompatTalk.Safe($"mikefix.json can't be read: {e.Message}"); }
        return null;
    }

    /// <summary>What all commands of MikeFix stand under. On a server they are for admins.</summary>
    internal static IChatCommand Root(ICoreAPI api)
    {
        var command = api.ChatCommands.GetOrCreate("mikefix").WithDescription("About MikeFix");
        return api.Side == EnumAppSide.Server ? command.RequiresPrivilege(Privilege.controlserver) : command;
    }
}
