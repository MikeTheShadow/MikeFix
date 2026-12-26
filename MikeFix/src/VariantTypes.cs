using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Variant = Vintagestory.API.Datastructures.OrderedDictionary<string, string>;

namespace MikeFix;

/// <summary>
/// Builds the JSON of one block/item/entity variant from the JSON of its type. The game copies the whole
/// type for every variant, including the tables for all other variants (texturesByType, shapeByType...),
/// and then deletes those again. This only copies what the variant ends up with. Same result, same order.
/// </summary>
internal static class VariantJson
{
    const string ByType = "byType";

    /// <summary>Never changes the source, so several variants can be built from it at once.</summary>
    public static JToken Resolve(JToken source, string codePath, Variant variant)
    {
        switch (source)
        {
            case JObject obj: return Resolve(obj, codePath, variant);
            case JArray array:
                var items = new JArray();
                foreach (var item in array) items.Add(Resolve(item, codePath, variant));
                return items;
            case JValue { Type: JTokenType.String, Value: string text } when text.Contains('{'):
                return new JValue(Placeholders.Fill(text, variant));
            default:
                return source.DeepClone();
        }
    }

    static JObject Resolve(JObject source, string codePath, Variant variant)
    {
        List<KeyValuePair<string, JToken>>? chosen = null;
        bool hasTables = false;
        foreach (var (key, value) in source)
        {
            if (!key.EndsWith(ByType, StringComparison.OrdinalIgnoreCase)) continue;
            hasTables = true;
            if (value is not JObject table) throw new FormatException("Invalid value at key: " + key);
            foreach (var (wildcard, choice) in table)
            {
                if (!WildcardUtil.Match(wildcard, codePath)) continue;
                string name = key[..^ByType.Length];
                chosen ??= [];
                // The game throws here too, and then ignores most of the type.
                if (chosen.Any(c => c.Key == name)) throw new ArgumentException("Two *byType tables for " + name);
                chosen.Add(new(name, choice!));
                break;
            }
        }

        var result = new JObject();
        foreach (var (key, value) in source)
        {
            if (hasTables && key.EndsWith(ByType, StringComparison.OrdinalIgnoreCase)) continue;
            int i = chosen?.FindIndex(c => c.Key == key) ?? -1;
            if (i < 0) result.Add(key, Resolve(value!, codePath, variant));
            else
            {
                result.Add(key, Resolve(value is JObject both ? Merged(both, chosen![i].Value) : chosen![i].Value, codePath, variant));
                chosen.RemoveAt(i);
            }
        }
        foreach (var (key, value) in chosen ?? []) 
        {
            // "fooByTypeByType" leaves a "fooByType" that the game no longer looks at.
            result[key] = Resolve(value, codePath, variant);
        }
        return result;
    }

    static JObject Merged(JObject existing, JToken choice)
    {
        var both = (JObject)existing.DeepClone();
        both.Merge(choice);
        return both;
    }
}

/// <summary>Fills {placeholders} in a string without building and running a regex for each one.</summary>
internal static class Placeholders
{
    public static string Fill(string text, Variant variant)
    {
        foreach (var (name, value) in variant) text = Fill(text, name, value);
        return text;
    }

    /// <summary>Replaces {name}, and groups that name it as one choice of several: {other|name}.</summary>
    public static string Fill(string text, string name, string value) =>
        TryFill(text, name, value, out var result) ? result : RegistryObject.FillPlaceHolder(text, name, value);

    /// <summary>False if the name or value has a special meaning in the regex the game puts them into.</summary>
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
