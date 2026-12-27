using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;

namespace MikeFix.SmallWorlds.Outside;

/// <summary>
/// The mod's file is also a program, for the day a small world, the game or a mod is broken: dotnet MikeFix.dll. It uses nothing of the game but the
/// files of SQLite. The game itself never calls any of this.
/// </summary>
internal static class Program
{
    const int Good = 0, NotSound = 1, CouldNot = 2;

    const string Help = """
        MikeFix, for worlds that were made smaller. Close the game or the server first.

          check <world>       says if a world is sound, and what is damaged. Changes nothing
          help                this text

          --game <folder>     where Vintage Story is, if it isn't found
        """;

    static int Main(string[] arguments)
    {
        var words = new List<string>();
        string? game = null;
        for (int i = 0; i < arguments.Length; i++)
        {
            if (arguments[i] == "--game" && i + 1 < arguments.Length) game = arguments[++i];
            else words.Add(arguments[i]);
        }
        if (words is ["help" or "--help" or "-h", ..]) return Say(Help, Good);
        if (words is not ["check", _]) return Say(Help, CouldNot);
        if (!SqliteFromGame.Use(game)) return Say("Vintage Story wasn't found. Its folder is needed for the files of SQLite in it. Name it with --game <folder>", CouldNot);
        try
        {
            return Check(words[1]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TypeInitializationException or BadImageFormatException or DllNotFoundException)
        {
            return Say("That didn't work: " + (e.InnerException ?? e).Message, CouldNot);
        }
    }

    // Not a part of Main: that would need SQLite before it is found.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Check(string world)
    {
        var report = Report.Of(world);
        foreach (var line in report.Lines()) Console.WriteLine(line);
        return report.Whole.Verdict switch
        {
            Verdict.Sound => Good,
            Verdict.UnknownFormat or Verdict.Unavailable => CouldNot,
            _ => NotSound
        };
    }

    static int Say(string text, int code)
    {
        Console.WriteLine(text);
        return code;
    }
}
