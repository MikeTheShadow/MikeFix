using System;
using System.Linq;
using System.Reflection;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace MikeFix;

/// <summary>What "mikefix config" answers: shows the settings of this side and changes them in the file. Doesn't change anything in the running world.</summary>
/// <param name="path">The settings file.</param>
/// <param name="command">How the command is called on this side, for the texts.</param>
/// <param name="dedicated">On a server without a player's own client.</param>
/// <param name="multiplayer">Whether the other side has settings of its own.</param>
internal sealed class ConfigTalk(string path, string command, bool dedicated, bool multiplayer)
{
    static readonly FieldInfo[] settings = typeof(MikeFixConfig).GetFields(BindingFlags.Public | BindingFlags.Instance);
    static readonly MikeFixConfig defaults = new();

    string From => dedicated ? "from the next start of the server" : "from the next time you join a world";

    /// <param name="words">Nothing, a setting or a part of its name, or that and what it should be.</param>
    public string Answer(string? words)
    {
        var parts = (words ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            return CompatTalk.Safe((parts.Length switch
            {
                0 => Overview(),
                1 => Show(parts[0]),
                2 => Change(parts[0], parts[1]),
                _ => $"That is too much at once. {Help}",
            }).TrimEnd());
        }
        catch (Exception e) { return CompatTalk.Safe($"Nothing has changed, because mikefix.json can't be read or written: {e.Message}"); }
    }

    string Help => $"{command} <setting> shows a setting, or all with that in their name. {command} <setting> on, off, a number or default changes it.";

    string Overview()
    {
        var saved = ConfigStore.Read(path);
        var changed = settings.Where(f => Text(f, saved) != Text(f, defaults) || Text(f, saved) != Text(f, MF.Config)).ToList();
        var text = new StringBuilder();
        text.AppendLine(changed.Count == 0 ? $"All {settings.Length} settings of MikeFix are at their defaults." : $"Of {settings.Length} settings of MikeFix, these differ from their defaults or have just been changed:");
        foreach (var field in changed) text.AppendLine(Line(field, saved));
        return text.Append(Help).ToString();
    }

    string Show(string name)
    {
        var found = Named(name);
        if (found.Length == 0) return Unknown(name);
        var saved = ConfigStore.Read(path);
        return string.Join('\n', found.Select(f => Line(f, saved)));
    }

    string Change(string name, string to)
    {
        var found = Named(name);
        if (found.Length == 0) return Unknown(name);
        if (found.Length > 1) return $"Nothing has changed, because several settings have that in their name: {string.Join(", ", found.Select(f => f.Name))}";
        var field = found[0];
        if (field.Name == nameof(MikeFixConfig.IgnorePatchesFrom)) return $"{field.Name} is changed with {command.Replace(" config", " compat")}, which also says what could go wrong.";
        object? value;
        if (to.Equals("default", StringComparison.OrdinalIgnoreCase)) value = field.GetValue(defaults);
        else if (field.FieldType == typeof(bool))
        {
            value = to.ToLowerInvariant() switch { "on" or "true" => true, "off" or "false" => false, _ => null };
            if (value == null) return $"{field.Name} can be on, off or default.";
        }
        else if (field.FieldType == typeof(int))
        {
            if (!int.TryParse(to, out int number) || number < 0) return $"{field.Name} has to be a whole number, or default.";
            value = number;
        }
        else return $"{field.Name} can only be changed in mikefix.json, in the folder ModConfig, or set to default.";

        var wanted = new MikeFixConfig();
        field.SetValue(wanted, value);
        string before = Text(field, ConfigStore.Read(path)), now = Text(field, wanted);
        if (before == now) return $"{field.Name} is already {now}{(now == Text(field, MF.Config) ? "" : ", " + From)}.";
        ConfigStore.Change(path, config => field.SetValue(config, value));
        var text = new StringBuilder($"Saved. {field.Name} is {now} {From}. It was {before}.\n");
        if (field.Name == nameof(MikeFixConfig.ConfigCommand) && value is false) text.AppendLine("This command is gone then. To get it back, change that in mikefix.json, in the folder ModConfig.");
        if (multiplayer) text.AppendLine(dedicated ? "This is for the server. Players have settings of their own: .mikefix config" : "This is for your game only. The server has settings of its own: /mikefix config");
        return text.ToString();
    }

    static FieldInfo[] Named(string name) => settings.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } exact ? [exact]
        : [.. settings.Where(f => f.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Name, StringComparer.Ordinal)];

    string Unknown(string name) => $"No setting has \"{name}\" in its name. {command} shows how this works.";

    string Line(FieldInfo field, MikeFixConfig saved)
    {
        string now = Text(field, MF.Config), next = Text(field, saved), usual = Text(field, defaults);
        return $" {field.Name}: {now}{(next == now ? "" : $", {next} {From}")}{(now == usual && next == usual ? "" : $" (default: {usual})")}";
    }

    static string Text(FieldInfo field, MikeFixConfig config) => field.GetValue(config) switch
    {
        bool on => on ? "on" : "off",
        string[] { Length: > 0 } list => string.Join(", ", list),
        null or "" or string[] => "empty",
        var other => other.ToString()!,
    };
}

internal static class ConfigCommands
{
    public static void Add(ICoreAPI api, string path)
    {
        if (!MF.Config.ConfigCommand) return;
        bool dedicated = api is ICoreServerAPI { Server.IsDedicated: true };
        var talk = new ConfigTalk(path, api.Side == EnumAppSide.Server ? "/mikefix config" : ".mikefix config", dedicated, dedicated || api is ICoreClientAPI { IsSinglePlayer: false });
        CompatCommands.Root(api).BeginSubCommand("config").WithDescription("Shows and changes the settings of MikeFix").WithArgs(api.ChatCommands.Parsers.OptionalAll("setting and value"))
            .HandleWith(args => TextCommandResult.Success(talk.Answer(args[0] as string))).EndSubCommand();
    }
}
