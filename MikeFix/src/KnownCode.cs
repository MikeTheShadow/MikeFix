using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;

namespace MikeFix;

/// <summary>
/// Which code of the game our replacements were written for. If an update of the game changes a method that we replace, ours
/// would go on doing what the old one did, and land made that way stays in the world. So a feature that replaces a method
/// is off unless that method is one it was compared with. known-game-code.txt lists those. To add a version, compare each replacement with the new code, then run the InstalledGame tests with MIKEFIX_LEARN_GAME=1.
/// </summary>
internal static class KnownCode
{
    static readonly Lazy<HashSet<string>> known = new(() =>
    {
        using var stream = typeof(KnownCode).Assembly.GetManifestResourceStream("known-game-code.txt") ?? throw new FileNotFoundException("known-game-code.txt");
        return [.. new StreamReader(stream).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    });
    static readonly ConcurrentDictionary<MethodBase, bool> answers = new();

    /// <summary>Only the game's own code is looked up: what other mods and libraries do is none of its versions.</summary>
    public static bool IsOfGame(MethodBase method) =>
        method.DeclaringType?.Assembly.GetName().Name is "VintagestoryLib" or "VintagestoryAPI" or "VSSurvivalMod" or "VSEssentials" or "VSCreativeMod";

    public static bool Knows(MethodBase method) => answers.GetOrAdd(method, m =>
    {
        if (!IsOfGame(m)) return true;
        try { return known.Value.Contains(Line(m)); }
        catch (Exception) { return false; } // code that can't be read is not the code we know
    });

    public static string Name(MethodBase method) => $"{method.DeclaringType?.Name}.{method.Name}";

    /// <summary>A method as it stands in the list: its whole name and what its code comes to.</summary>
    public static string Line(MethodBase method) => $"{method.FullDescription()} = {Fingerprint(method)}";

    /// <summary>For a mod's method that ours replaces: whether it is, with all it calls in that mod, one of those ours was compared with.</summary>
    public static bool IsSame(MethodBase method, params string[] knownFingerprints)
    {
        try { return knownFingerprints.Contains(FingerprintWithCalled(method)); }
        catch (Exception) { return false; } // code that can't be read is not the code we know
    }

    public static string FingerprintWithCalled(MethodBase method) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(';', CalledBy(method).Select(Fingerprint)))))[..16];

    /// <summary>The method and everything it leads to in the same mod.</summary>
    internal static List<MethodBase> CalledBy(MethodBase method)
    {
        var all = new List<MethodBase> { method };
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i].GetMethodBody() == null) continue;
            foreach (var (_, operand) in PatchProcessor.ReadMethodBody(all[i]))
            {
                if (operand is not MethodBase called || called.DeclaringType is not { } type || type.Assembly != method.DeclaringType?.Assembly) continue;
                if (!all.Contains(called)) all.Add(called);
                // What an iterator does is in a class of its own, which is only created here.
                if (called.IsConstructor && type.Name.StartsWith('<')) all.AddRange(type.GetMethods(AccessTools.allDeclared).Where(m => !all.Contains(m)));
            }
        }
        return all;
    }

    /// <summary>Where a jump goes. Harmony gives the instruction there, of a type it keeps to itself.</summary>
    internal static object? Offset(object? instruction) => instruction == null ? null : AccessTools.Field(instruction.GetType(), "offset")?.GetValue(instruction);

    /// <summary>The same for the same code, wherever the compiler put it: names instead of the numbers in the file.</summary>
    static string Fingerprint(MethodBase method)
    {
        if (method.GetMethodBody() is not { } body) return "none";
        var text = new StringBuilder();
        foreach (var local in body.LocalVariables) text.Append(local.LocalType.FullDescription()).Append(';');
        foreach (var clause in body.ExceptionHandlingClauses) text.Append($"{clause.Flags} {clause.TryOffset} {clause.TryLength} {clause.HandlerOffset} {clause.HandlerLength};");
        foreach (var (code, operand) in PatchProcessor.ReadMethodBody(method))
        {
            text.Append('\n').Append(code.Name).Append(' ');
            switch (operand)
            {
                case null: break;
                case MethodBase m: text.Append(m.FullDescription()); break;
                case FieldInfo f: text.Append(f.DeclaringType?.FullDescription()).Append("::").Append(f.Name); break;
                case Type t: text.Append(t.FullDescription()); break;
                case LocalVariableInfo l: text.Append(l.LocalIndex); break;
                case ParameterInfo p: text.Append(p.Position); break;
                case IFormattable number: text.Append(number.ToString(null, System.Globalization.CultureInfo.InvariantCulture)); break;
                case string s: text.Append(s); break;
                case Array many: foreach (var jump in many) text.Append(Offset(jump)).Append(','); break; // of a switch
                case var jump when Offset(jump) is { } offset: text.Append(offset); break;
                default: throw new NotSupportedException($"{operand.GetType()} in {method.FullDescription()}");
            }
        }
        // The compiler numbers these through a whole class, so they change with code that doesn't matter here.
        var steady = Regex.Replace(text.ToString(), @"(DisplayClass|<>9__|b__|g__\w+\|)\d+(_\d+)?", "$1");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(steady)))[..16];
    }
}
