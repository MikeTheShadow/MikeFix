using System;

namespace MikeFix;

/// <summary>Fills {placeholders} in a string without building and running a regex for each one.</summary>
internal static class Placeholders
{
    /// <summary>Replaces {name}, and groups that name it as one choice of several: {other|name}. False if the name or value has a special meaning in the regex the game puts them into.</summary>
    public static bool TryFill(string text, string name, string value, out string result)
    {
        result = text;
        if (text == null || name == null || value == null || !IsPlain(name) || value.Contains('$')) return false;
        System.Text.StringBuilder? sb = null;
        int done = 0, open = -1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '{') open = i;
            else if (text[i] == '}' && open >= 0)
            {
                if (Names(text.AsSpan(open + 1, i - open - 1), name))
                {
                    (sb ??= new()).Append(text, done, open - done).Append(value);
                    done = i + 1;
                }
                open = -1;
            }
        }
        if (sb != null) result = sb.Append(text, done, text.Length - done).ToString();
        return true;
    }

    static bool Names(ReadOnlySpan<char> group, string name)
    {
        foreach (var part in group.Split('|')) if (group[part].SequenceEqual(name)) return true;
        return false;
    }

    static bool IsPlain(string name)
    {
        if (name.Length == 0) return false;
        foreach (char c in name) if (!char.IsLetterOrDigit(c) && c is not ('-' or '_')) return false;
        return true;
    }
}
