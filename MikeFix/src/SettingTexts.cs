using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace MikeFix;

/// <summary>What each setting does, for players, from setting-texts.md.</summary>
internal static class SettingTexts
{
    static readonly Lazy<Dictionary<string, string>> all = new(() =>
    {
        using var stream = typeof(SettingTexts).Assembly.GetManifestResourceStream("setting-texts.md");
        if (stream == null) return [];
        using var reader = new StreamReader(stream);
        return Read(reader.ReadToEnd());
    });

    /// <returns>As the game's windows understand it. Null if there is none.</returns>
    public static string? For(string setting) => all.Value.GetValueOrDefault(setting);

    /// <summary>A heading with the settings, separated by commas, then the text about them.</summary>
    internal static Dictionary<string, string> Read(string file)
    {
        var texts = new Dictionary<string, string>();
        foreach (string entry in file.Replace("\r", "").Split("\n## ").Skip(1))
        {
            int end = entry.IndexOf('\n');
            if (end < 0) continue;
            string text = Shown(entry[end..].Trim());
            foreach (string name in entry[..end].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) texts[name] = text;
        }
        return texts;
    }

    static string Shown(string text)
    {
        text = CompatTalk.Safe(text.Replace("->", "to").Replace("`", ""));
        text = Regex.Replace(text, @"\*\*(.+?)\*\*", "<strong>$1</strong>");
        text = Regex.Replace(text, "^- ", "\u2022 ", RegexOptions.Multiline);
        return Regex.Replace(text, "\n{2,}", "\n").Replace("\n", "<br>");
    }
}
